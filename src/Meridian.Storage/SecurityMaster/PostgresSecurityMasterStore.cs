using System.Data;
using System.Text.Json;
using Meridian.Contracts.SecurityMaster;
using Meridian.Core.Serialization;
using Meridian.Storage.SecurityMaster.AssetPacks;
using Npgsql;
using NpgsqlTypes;

namespace Meridian.Storage.SecurityMaster;

public sealed partial class PostgresSecurityMasterStore : ISecurityMasterStore, ICurrentSecurityBatchReader,
    ISecurityProjectionBatchReader
{
    private const string OptionContractProjectionTable = "option_contract_projection";
    private const string OptionSeriesProjectionTable = "option_series_projection";
    private const string OptionLifecycleProjectionTable = "option_lifecycle_projection";
    private const string OptionAliasProjectionTable = "option_alias_projection";

    /// <summary>
    /// A registered per-asset-class relational projection writer: the asset class it owns and the
    /// upsert-or-delete operation the store fans out to for every persisted record.
    /// </summary>
    private sealed record AssetProjectionWriter(
        string AssetClass,
        Func<PostgresSecurityMasterStore, NpgsqlConnection, NpgsqlTransaction, SecurityProjectionRecord, CancellationToken, Task> WriteAsync);

    /// <summary>
    /// The projection writers the declarative <see cref="SecurityTermsProjectionRegistry"/> cannot
    /// express. Every other class — including Bond, whose three sibling tables are now registry
    /// satellites — is a descriptor. Option stays here because its tables are keyed by contract
    /// symbol rather than security, its alias table fans out from the record's aliases, its
    /// lifecycle row has an insert-only <c>listed_at</c>, and
    /// <see cref="PostgresOptionReferenceProjectionStore"/> writes the same tables from quotes.
    /// CustomAsset is here because its fields are governed per profile and have no fixed column
    /// set: it projects one row per <c>profileFields</c> key (migration 064), keyed by security and
    /// field rather than a column per term.
    /// </summary>
    private static readonly IReadOnlyList<AssetProjectionWriter> HandWrittenProjectionWriters =
        SecurityTermsStorageModules.All
            .Where(static contribution => contribution.SpecializedWriter is not null)
            .Select(static contribution => new AssetProjectionWriter(contribution.AssetClass, contribution.SpecializedWriter!))
            .ToArray();

    /// <summary>
    /// The ordered registry of per-asset-class projection writers. Replaces the previous hard-coded
    /// fan-out block so adding a projected asset class is a single additive registration here, and the
    /// projected set is enumerable for the catalog-vs-projection coverage guard.
    /// <para>
    /// Anything a class can state declaratively — a table, its columns, and the declared terms they
    /// read — is a descriptor in <see cref="SecurityTermsProjectionRegistry"/> instead of another
    /// copy of the same gate/read/upsert/delete method, and is appended here.
    /// </para>
    /// </summary>
    private static readonly IReadOnlyList<AssetProjectionWriter> ProjectionWriters =
    [
        .. HandWrittenProjectionWriters,
        .. SecurityTermsProjectionRegistry.Descriptors.Select(static descriptor =>
            new AssetProjectionWriter(
                descriptor.AssetClass,
                (store, c, t, r, ct) => store.WriteTermsProjectionAsync(descriptor, c, t, r, ct)))
    ];

    /// <summary>
    /// The asset classes projected by a specialized writer. Locked to the classes the asset-class
    /// registry declares <see cref="SecurityTermsProjectionKind.Specialized"/>.
    /// </summary>
    internal static IReadOnlyList<string> SpecializedProjectionAssetClasses { get; } =
        HandWrittenProjectionWriters.Select(static writer => writer.AssetClass).ToArray();

    /// <summary>The asset classes that have a dedicated relational projection, in fan-out order.</summary>
    internal static IReadOnlyList<string> ProjectedAssetClasses { get; } =
        ProjectionWriters.Select(static writer => writer.AssetClass).ToArray();

    /// <summary>
    /// The writers an upsert runs, by the asset class the <c>securities</c> row held before the
    /// write and the class it holds now. A projection row for class X can only exist while the
    /// security's stored class is X (every write path goes through <see cref="UpsertProjectionCoreAsync"/>,
    /// which clears X's rows the moment the class moves on), so a write has to visit at most two
    /// writers: the current class's, which upserts or clears its own rows depending on the gates,
    /// and the prior class's when the class changed, which clears the rows it left behind. Every
    /// other writer would delete rows that cannot be there. Returned in registry order, so a class
    /// change clears the old projection before the new one is published when the old writer is
    /// registered first.
    /// </summary>
    internal static IReadOnlyList<string> ProjectionWritersFor(string? priorAssetClass, string currentAssetClass)
    {
        ArgumentNullException.ThrowIfNull(currentAssetClass);

        var classChanged = priorAssetClass is not null
            && !string.Equals(priorAssetClass, currentAssetClass, StringComparison.OrdinalIgnoreCase);

        return ProjectionWriters
            .Where(writer =>
                string.Equals(writer.AssetClass, currentAssetClass, StringComparison.OrdinalIgnoreCase)
                || (classChanged && string.Equals(writer.AssetClass, priorAssetClass, StringComparison.OrdinalIgnoreCase)))
            .Select(static writer => writer.AssetClass)
            .ToArray();
    }

    private static readonly IReadOnlyDictionary<string, AssetProjectionWriter> ProjectionWritersByAssetClass =
        ProjectionWriters.ToDictionary(static writer => writer.AssetClass, StringComparer.OrdinalIgnoreCase);

    private readonly SecurityMasterOptions _options;
    private readonly SecurityMasterNodeIdentity _nodeIdentity;

    public PostgresSecurityMasterStore(SecurityMasterOptions options, SecurityMasterNodeIdentity? nodeIdentity = null)
    {
        _options = options;
        _nodeIdentity = nodeIdentity ?? SecurityMasterNodeIdentity.CreateNew();
    }

    public async Task UpsertProjectionAsync(SecurityProjectionRecord record, CancellationToken ct = default)
    {
        // Inside a canonical write scope the projection joins the shared transaction with the event
        // append and field attribution; its change notification is delivered when that commits.
        if (PostgresSecurityMasterMutation.IsActiveFor(_options, record.SecurityId))
        {
            await using var lease = await PostgresSecurityMasterMutation.OpenConnectionAsync(_options, ct).ConfigureAwait(false);
            if (await UpsertProjectionCoreAsync(lease.Connection, lease.Transaction!, record, ct).ConfigureAwait(false))
            {
                await NotifyProjectionChangedAsync(
                    lease.Connection,
                    lease.Transaction!,
                    SecurityProjectionChangeNotification.ForSecurity(_nodeIdentity.NodeId, record.SecurityId, record.Version),
                    ct).ConfigureAwait(false);
            }

            return;
        }

        await using var connection = await OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(ct).ConfigureAwait(false);
        if (await UpsertProjectionCoreAsync(connection, transaction, record, ct).ConfigureAwait(false))
        {
            await NotifyProjectionChangedAsync(
                connection,
                transaction,
                SecurityProjectionChangeNotification.ForSecurity(_nodeIdentity.NodeId, record.SecurityId, record.Version),
                ct).ConfigureAwait(false);
        }
        await transaction.CommitAsync(ct).ConfigureAwait(false);
    }

    public async Task PersistProjectionBatchAsync(
        string projectionName,
        long lastGlobalSequence,
        IReadOnlyList<SecurityProjectionRecord> records,
        CancellationToken ct = default)
    {
        await using var connection = await OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(ct).ConfigureAwait(false);

        var acceptedRecords = new List<SecurityProjectionRecord>(records.Count);
        // Consistent row-lock ordering also keeps overlapping rebuild batches from deadlocking.
        foreach (var record in records.OrderBy(record => record.SecurityId).ThenBy(record => record.Version))
        {
            if (await UpsertProjectionCoreAsync(connection, transaction, record, ct).ConfigureAwait(false))
                acceptedRecords.Add(record);
        }

        if (acceptedRecords.Count > SecurityProjectionChangeNotification.MaxPerSecurityNotificationsPerBatch)
        {
            await NotifyProjectionChangedAsync(
                connection,
                transaction,
                SecurityProjectionChangeNotification.ForResync(_nodeIdentity.NodeId),
                ct).ConfigureAwait(false);
        }
        else
        {
            foreach (var record in acceptedRecords)
            {
                await NotifyProjectionChangedAsync(
                    connection,
                    transaction,
                    SecurityProjectionChangeNotification.ForSecurity(_nodeIdentity.NodeId, record.SecurityId, record.Version),
                    ct).ConfigureAwait(false);
            }
        }

        if (acceptedRecords.Count > 0)
        {
            // A rebuild rewrites governed projections from the event log; record that it happened,
            // and which records it wrote, in the append-only governance log in the same transaction.
            await PostgresSecurityGovernanceEventLog.AppendAsync(
                connection,
                transaction,
                _options.Schema,
                securityId: null,
                SecurityGovernanceStreams.ProjectionRebuild,
                "ProjectionBatchRebuilt",
                "security-master.rebuild",
                DateTimeOffset.UtcNow,
                new ProjectionBatchRebuiltPayload(
                    projectionName,
                    lastGlobalSequence,
                    acceptedRecords.Select(static record => new ProjectionBatchRebuiltRecord(record.SecurityId, record.Version)).ToArray()),
                ct).ConfigureAwait(false);
        }

        await SaveCheckpointCoreAsync(connection, transaction, projectionName, lastGlobalSequence, ct).ConfigureAwait(false);
        await transaction.CommitAsync(ct).ConfigureAwait(false);
    }

    public async Task DeactivateProjectionAsync(Guid securityId, DateTimeOffset effectiveTo, long version, CancellationToken ct = default)
    {
        await using var connection = await OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(ct).ConfigureAwait(false);
        int updated;
        await using (var command = connection.CreateCommand())
        {
            command.Transaction = transaction;
            command.CommandText =
                $"""
                update {Qualified("securities")}
                set status = 'Inactive',
                    effective_to = @effective_to,
                    version = @version
                where security_id = @security_id and version <= @version;
                """;
            command.Parameters.AddWithValue("security_id", securityId);
            command.Parameters.AddWithValue("effective_to", effectiveTo.UtcDateTime);
            command.Parameters.AddWithValue("version", version);
            updated = await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }

        if (updated > 0)
        {
            await NotifyProjectionChangedAsync(
                connection,
                transaction,
                SecurityProjectionChangeNotification.ForSecurity(_nodeIdentity.NodeId, securityId, version),
                ct).ConfigureAwait(false);
        }

        await transaction.CommitAsync(ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Queues a projection-change notification on the writing transaction. PostgreSQL delivers a
    /// <c>NOTIFY</c> issued inside a transaction only when that transaction commits (and drops it on
    /// rollback), so other nodes can never observe a change the durable store does not hold.
    /// </summary>
    private async Task NotifyProjectionChangedAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        SecurityProjectionChangeNotification notification,
        CancellationToken ct)
    {
        if (!_options.ProjectionCacheNotificationsEnabled)
        {
            return;
        }

        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "select pg_notify(@channel, @payload);";
        command.Parameters.AddWithValue("channel", SecurityProjectionChangeNotification.ChannelFor(_options.Schema));
        command.Parameters.AddWithValue("payload", notification.ToPayload());
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    public async Task<SecurityDetailDto?> GetDetailAsync(Guid securityId, CancellationToken ct = default)
    {
        var projection = await GetProjectionAsync(securityId, ct).ConfigureAwait(false);
        return projection is null ? null : SecurityMasterDbMapper.ToDetail(projection);
    }

    public async Task<SecurityProjectionRecord?> GetProjectionAsync(Guid securityId, CancellationToken ct = default)
    {
        if (PostgresSecurityMasterMutation.IsActiveFor(_options, securityId))
        {
            await using var lease = await PostgresSecurityMasterMutation.OpenConnectionAsync(_options, ct).ConfigureAwait(false);
            return await GetProjectionCoreAsync(lease.Connection, securityId, ct).ConfigureAwait(false);
        }
        await using var connection = await OpenConnectionAsync(ct).ConfigureAwait(false);
        return await GetProjectionCoreAsync(connection, securityId, ct).ConfigureAwait(false);
    }

    public async Task<SecurityProjectionRecord?> GetByIdentifierAsync(SecurityIdentifierKind kind, string value, string? provider, DateTimeOffset asOfUtc, bool includeInactive, CancellationToken ct = default)
    {
        await using var connection = await OpenConnectionAsync(ct).ConfigureAwait(false);
        var securityId = await ResolveSecurityIdAsync(connection, kind, value, provider, asOfUtc, includeInactive, ct).ConfigureAwait(false);
        return securityId is null ? null : await GetProjectionCoreAsync(connection, securityId.Value, ct).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<Guid>> FindSecurityIdsByIdentifierAsync(
        SecurityIdentifierKind kind,
        string value,
        DateTimeOffset asOfUtc,
        bool includeInactive,
        CancellationToken ct = default)
    {
        // Provider-less and ambiguity-preserving, for provider-scoped kinds too.
        var windows = await LoadClaimWindowsAsync(kind, value, scoped: false, provider: null, ct).ConfigureAwait(false);
        return
        [
            .. SecurityIdentityClaims.InWindow(windows, asOfUtc, asOfUtc)
                .Where(claim => includeInactive || claim.IsActive)
                .Select(static claim => claim.SecurityId)
                .Take(16)
        ];
    }

    public async Task<IReadOnlyList<SecuritySummaryDto>> SearchAsync(SecuritySearchRequest request, CancellationToken ct = default)
    {
        await using var connection = await OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var command = connection.CreateCommand();

        var trimmedQuery = request.Query.Trim();
        var useFts = trimmedQuery.Length >= 2;
        // Every value starts with a blank prefix, so a blank query browses in either mode.
        var prefixOnly = request.PrefixOnly && trimmedQuery.Length > 0;

        // Read metadata in the same statement snapshot as ranking and pagination.
        const string summaryColumns = "security_id, asset_class, status, display_name, primary_identifier_kind, primary_identifier_value, currency, version";

        var assetClassFilter = request.AssetClass is null ? string.Empty : " and asset_class = @asset_class";

        // Use full-text search when the query is long enough for meaningful tokenisation.
        // The ILIKE fallback catches short identifiers (e.g. "GE", "T") that tsvector skips.
        command.CommandText = prefixOnly
            ? $"""
               select {summaryColumns}
               from {Qualified("securities")}
               where (security_id::text = @exact_id
                   or lower(primary_identifier_value) = lower(@query)
                   or lower(display_name) = lower(@query)
                   or (length(@query) >= 2 and (
                       starts_with(security_id::text, lower(@query))
                       or starts_with(lower(primary_identifier_value), lower(@query))
                       or starts_with(lower(display_name), lower(@query)))))
                 and (@active_only = false or status = 'Active'){assetClassFilter}
               order by case
                   when security_id::text = @exact_id then 0
                   when lower(primary_identifier_value) = lower(@query) or lower(display_name) = lower(@query) then 1
                   when starts_with(security_id::text, lower(@query)) or starts_with(lower(primary_identifier_value), lower(@query)) then 2
                   else 3 end, display_name, security_id
               limit @take offset @skip;
               """
            : useFts
            ? $"""
               select {summaryColumns}
               from {Qualified("securities")}
               where (
                   search_vector @@ plainto_tsquery('simple', @query)
                   or display_name ilike @pattern
                   or primary_identifier_value ilike @pattern)
                 and (@active_only = false or status = 'Active'){assetClassFilter}
               order by ts_rank(search_vector, plainto_tsquery('simple', @query)) desc, display_name, security_id
               limit @take offset @skip;
               """
            : $"""
               select {summaryColumns}
               from {Qualified("securities")}
               where (
                   display_name ilike @pattern
                   or primary_identifier_value ilike @pattern)
                 and (@active_only = false or status = 'Active'){assetClassFilter}
               order by display_name, security_id
               limit @take offset @skip;
               """;

        command.Parameters.AddWithValue("query", trimmedQuery);
        if (prefixOnly)
        {
            command.Parameters.AddWithValue("exact_id", Guid.TryParse(trimmedQuery, out var id) ? id.ToString("D") : string.Empty);
        }
        else
        {
            command.Parameters.AddWithValue("pattern", $"%{trimmedQuery}%");
        }
        command.Parameters.AddWithValue("active_only", request.ActiveOnly);
        if (request.AssetClass is not null)
            command.Parameters.AddWithValue("asset_class", request.AssetClass);
        command.Parameters.AddWithValue("take", request.Take);
        command.Parameters.AddWithValue("skip", request.Skip);

        var results = new List<SecuritySummaryDto>();
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            results.Add(new SecuritySummaryDto(
                reader.GetGuid(0),
                reader.GetString(1),
                SecurityMasterEnumReads.ParseOrFallback(reader.GetString(2), SecurityStatusDto.Unknown),
                reader.GetString(3),
                $"{reader.GetString(4)}:{reader.GetString(5)}",
                reader.GetString(6),
                reader.GetInt64(7)));
        }

        return results;
    }

    public Task<IReadOnlyList<SecurityProjectionRecord>> LoadAllAsync(CancellationToken ct = default)
        => LoadByStatusAsync(activeOnly: false, ct);

    public Task<IReadOnlyList<SecurityProjectionRecord>> LoadActiveAsync(CancellationToken ct = default)
        => LoadByStatusAsync(activeOnly: true, ct);

    private async Task<IReadOnlyList<SecurityProjectionRecord>> LoadByStatusAsync(
        bool activeOnly, CancellationToken ct)
    {
        await using var connection = await OpenConnectionAsync(ct).ConfigureAwait(false);
        // One snapshot for the ids and every chunk: a concurrent amendment is seen whole or not at all.
        await using var snapshot = await connection.BeginTransactionAsync(IsolationLevel.RepeatableRead, ct).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.Transaction = snapshot;
        command.CommandText =
            $"""
            select security_id from {Qualified("securities")}
            where (@active_only = false or status = 'Active')
            order by display_name;
            """;
        command.Parameters.AddWithValue("active_only", activeOnly);

        var ids = new List<Guid>();
        await using (var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false))
        {
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                ids.Add(reader.GetGuid(0));
            }
        }

        var results = await ReadOrderedProjectionsAsync(connection, snapshot, ids, ct).ConfigureAwait(false);
        await snapshot.CommitAsync(ct).ConfigureAwait(false);
        return results;
    }

    /// <summary>
    /// One aggregate over <c>securities</c> (ADR-024 decision 5): a row is untagged when its
    /// payload is not a JSON object or its <c>termsFormat</c> member is absent or not a string —
    /// the same verdict <c>SecurityTermsEnvelope.GetDeclaredFormat</c> reaches, without loading a
    /// single projection. <c>SecurityMasterPostgresRoundTripTests</c> pins the SQL to the C#
    /// semantics row by row.
    /// </summary>
    public async Task<int> CountUntaggedAssetSpecificTermsAsync(CancellationToken ct = default)
    {
        await using var connection = await OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText =
            $"""
            select count(*) from {Qualified("securities")}
            where jsonb_typeof(asset_specific_terms) is distinct from 'object'
               or jsonb_typeof(asset_specific_terms -> 'termsFormat') is distinct from 'string';
            """;
        var result = await command.ExecuteScalarAsync(ct).ConfigureAwait(false);
        return Convert.ToInt32(result, System.Globalization.CultureInfo.InvariantCulture);
    }

    public async Task<long?> GetCheckpointAsync(string projectionName, CancellationToken ct = default)
    {
        await using var connection = await OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText =
            $"""
            select last_global_sequence
            from {Qualified("projection_checkpoint")}
            where projection_name = @projection_name;
            """;
        command.Parameters.AddWithValue("projection_name", projectionName);
        var result = await command.ExecuteScalarAsync(ct).ConfigureAwait(false);
        return result is null or DBNull ? null : (long)result;
    }

    public async Task SaveCheckpointAsync(string projectionName, long lastGlobalSequence, CancellationToken ct = default)
    {
        await using var connection = await OpenConnectionAsync(ct).ConfigureAwait(false);
        await SaveCheckpointCoreAsync(connection, transaction: null, projectionName, lastGlobalSequence, ct).ConfigureAwait(false);
    }

    private async Task<bool> UpsertProjectionCoreAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        SecurityProjectionRecord record,
        CancellationToken ct)
    {
        // Validate before any SQL mutation, including generic/hand-written projections. A rejected
        // schedule must not delete prior children, advance the retained version or move a replay
        // checkpoint. The original term blob remains the evidence written below.
        var scheduleTerms = SecurityAssetClassTermsUpgrader.TryUpgradeForRead(record.AssetClass, record.AssetSpecificTerms, out var upgradedTerms)
            ? upgradedTerms
            : record.AssetSpecificTerms;
        SecurityEconomicScheduleParser.Parse(scheduleTerms, record.CommonTerms).ThrowIfInvalid();

        // The class the row held before this write decides which stale projection, if any, has to
        // be cleared below. Read under a per-security advisory lock plus the row lock the upsert is
        // about to take anyway, so a competing writer cannot change the class — or create the row
        // — between this read and the upsert's own ON CONFLICT recheck.
        var priorAssetClass = await ReadAssetClassForUpdateAsync(connection, transaction, record.SecurityId, ct).ConfigureAwait(false);

        await using (var command = connection.CreateCommand())
        {
            command.Transaction = transaction;
            command.CommandText =
                $"""
                insert into {Qualified("securities")} as retained (
                    security_id, asset_class, status, display_name, currency, country_of_risk, issuer_name,
                    exchange_code, listing_mic, lot_size, tick_size, primary_identifier_kind, primary_identifier_value,
                    normalized_primary_identifier_value,
                    common_terms, asset_specific_terms, provenance, version, schema_version, terms_format,
                    effective_from, effective_to)
                values (
                    @security_id, @asset_class, @status, @display_name, @currency, @country_of_risk, @issuer_name,
                    @exchange_code, @listing_mic, @lot_size, @tick_size, @primary_identifier_kind, @primary_identifier_value,
                    @normalized_primary_identifier_value,
                    @common_terms::jsonb, @asset_specific_terms::jsonb, @provenance::jsonb, @version, @schema_version,
                    @terms_format, @effective_from, @effective_to)
                on conflict (security_id) do update set
                    asset_class = excluded.asset_class,
                    status = excluded.status,
                    display_name = excluded.display_name,
                    currency = excluded.currency,
                    country_of_risk = excluded.country_of_risk,
                    issuer_name = excluded.issuer_name,
                    exchange_code = excluded.exchange_code,
                    listing_mic = excluded.listing_mic,
                    lot_size = excluded.lot_size,
                    tick_size = excluded.tick_size,
                    primary_identifier_kind = excluded.primary_identifier_kind,
                    primary_identifier_value = excluded.primary_identifier_value,
                    normalized_primary_identifier_value = excluded.normalized_primary_identifier_value,
                    common_terms = excluded.common_terms,
                    asset_specific_terms = excluded.asset_specific_terms,
                    provenance = excluded.provenance,
                    version = excluded.version,
                    schema_version = excluded.schema_version,
                    terms_format = excluded.terms_format,
                    effective_from = excluded.effective_from,
                    effective_to = excluded.effective_to
                where retained.version <= excluded.version;
                """;

            // Promote the asset-specific-terms schema version into the queryable schema_version column.
            // The column has ONE definition, shared with migration 024's backfill: the version stamped
            // on the STORED blob (a payload with no explicit schemaVersion resolves to the legacy
            // default). It is deliberately not the post-upcast version — the stored payload is
            // written unchanged so no read path observes an altered blob, and a cross-family
            // economic-terms document sitting in this slot must be selectable by
            // `where schema_version = 2` for the audit and compatibility queries the column exists
            // for. Readability stays the mapping guard's decision, which resolves the version from
            // the blob through the upcaster chain and never consults this column.
            var schemaVersion = SecurityAssetSpecificTermsV0ToCurrentUpcaster.ResolveSchemaVersion(record.AssetSpecificTerms);
            var termsFormat = ResolveStorableTermsFormat(record);

            command.Parameters.AddWithValue("security_id", record.SecurityId);
            command.Parameters.AddWithValue("asset_class", record.AssetClass);
            command.Parameters.AddWithValue("status", record.Status.ToString());
            command.Parameters.AddWithValue("display_name", record.DisplayName);
            command.Parameters.AddWithValue("currency", record.Currency);
            command.Parameters.AddWithValue("country_of_risk", (object?)GetOptionalString(record.CommonTerms, "countryOfRisk") ?? DBNull.Value);
            command.Parameters.AddWithValue("issuer_name", (object?)GetOptionalString(record.CommonTerms, "issuerName") ?? DBNull.Value);
            command.Parameters.AddWithValue("exchange_code", (object?)GetOptionalString(record.CommonTerms, "exchange") ?? DBNull.Value);
            command.Parameters.AddWithValue("listing_mic", (object?)ResolveListingMic(record.CommonTerms) ?? DBNull.Value);
            command.Parameters.AddWithValue("lot_size", (object?)GetOptionalDecimal(record.CommonTerms, "lotSize") ?? DBNull.Value);
            command.Parameters.AddWithValue("tick_size", (object?)GetOptionalDecimal(record.CommonTerms, "tickSize") ?? DBNull.Value);
            command.Parameters.AddWithValue("primary_identifier_kind", record.PrimaryIdentifierKind);
            command.Parameters.AddWithValue("primary_identifier_value", record.PrimaryIdentifierValue);
            command.Parameters.AddWithValue("normalized_primary_identifier_value", NormalizePrimaryIdentifierValue(record));
            command.Parameters.AddWithValue("common_terms", record.CommonTerms.GetRawText());
            command.Parameters.AddWithValue("asset_specific_terms", record.AssetSpecificTerms.GetRawText());
            command.Parameters.AddWithValue("provenance", record.Provenance.GetRawText());
            command.Parameters.AddWithValue("version", record.Version);
            command.Parameters.AddWithValue("schema_version", schemaVersion);
            command.Parameters.AddWithValue("terms_format", termsFormat);
            command.Parameters.AddWithValue("effective_from", record.EffectiveFrom.UtcDateTime);
            command.Parameters.AddWithValue("effective_to", (object?)record.EffectiveTo?.UtcDateTime ?? DBNull.Value);
            // ON CONFLICT locks and rechecks the retained row after a competing writer commits.
            // A skipped parent must skip every child replacement/deletion and its notification;
            // checking the version in application code before this statement would still race.
            if (await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false) == 0)
                return false;
        }

        await ReplaceIdentifiersAsync(connection, transaction, record.SecurityId, record.Identifiers, ct).ConfigureAwait(false);
        // The securities upsert above holds the parent row lock that alias writes also take first,
        // so the recorded alias history cannot move between this stamp check and the replacement.
        // A record carrying aliases read before a later alias write is an echo of superseded state:
        // writing it back would durably undo that correction, so the current rows are kept instead.
        if (record.Aliases is SecurityAliasSnapshot snapshot
            && await ReadAliasRevisionStampAsync(connection, record.SecurityId, ct).ConfigureAwait(false) != snapshot.RevisionStamp)
        {
            record = record with
            {
                Aliases = await LoadAliasesAsync(connection, record.SecurityId, ct).ConfigureAwait(false)
            };
        }
        else
        {
            await ReplaceAliasesAsync(connection, transaction, record.SecurityId, record.Aliases, ct).ConfigureAwait(false);
        }

        // Fan out to the per-asset-class projection writers this write can affect: the current
        // class's writer upserts its projection (or clears it when a gate fails), and when the class
        // changed, the prior class's writer runs against the non-matching record and clears the rows
        // it left behind. Running every registered writer here used to cost one delete per table
        // for rows that cannot exist (N6 in the extensibility review); ProjectionWritersFor states
        // the invariant that makes the narrower visit sufficient. Adding a projected asset class is
        // still a single additive registration in ProjectionWriters.
        foreach (var assetClass in ProjectionWritersFor(priorAssetClass, record.AssetClass))
        {
            await ProjectionWritersByAssetClass[assetClass].WriteAsync(this, connection, transaction, record, ct).ConfigureAwait(false);
        }

        // The underlying graph follows the terms: the derived edges are rewritten with every
        // projection write, in the same transaction, so the graph never shows a dependency the
        // terms no longer state. Declared edges are owned by the graph store and left alone.
        await SecurityUnderlyingLinkWriter.ReplaceDerivedAsync(connection, transaction, _options.Schema, record, ct).ConfigureAwait(false);

        return true;
    }

    /// <summary>
    /// The asset class the <c>securities</c> row currently holds, locked for the rest of the
    /// transaction, or <see langword="null"/> when the security has never been projected.
    /// <para>
    /// A row lock cannot serialize an absent key: two transactions creating the same security for
    /// the first time would both read "no row", both skip the prior-class cleanup, and the one that
    /// loses the ON CONFLICT race would leave its projection beside the winner's. The per-security
    /// advisory lock taken first serializes those first writes too, so a null here means the row
    /// did not exist and no concurrent writer can create it before this transaction's upsert.
    /// The lock is transaction-scoped and released at commit.
    /// </para>
    /// </summary>
    private async Task<string?> ReadAssetClassForUpdateAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        Guid securityId,
        CancellationToken ct)
    {
        await using (var lockCommand = connection.CreateCommand())
        {
            lockCommand.Transaction = transaction;
            lockCommand.CommandText = "select pg_advisory_xact_lock(hashtextextended(@lock_scope, 0));";
            lockCommand.Parameters.AddWithValue("lock_scope", $"{_options.Schema}.securities:{securityId:N}");
            await lockCommand.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }

        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = $"select asset_class from {Qualified("securities")} where security_id = @security_id for update;";
        command.Parameters.AddWithValue("security_id", securityId);
        var result = await command.ExecuteScalarAsync(ct).ConfigureAwait(false);
        return result is string assetClass ? assetClass : null;
    }

    internal async Task UpsertOptionProjectionTablesAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        SecurityProjectionRecord record,
        CancellationToken ct)
    {
        // Option is no longer the only Specialized class (CustomAsset is too), so the option tables
        // also require the OCC-symbol fact: a record that moved from Option to CustomAsset must clear
        // them. Option is the only Specialized class keyed by OCC contract symbols.
        var descriptor = SecurityAssetClassCatalog.GetOrDefault(record.AssetClass);
        if (!descriptor.UsesOccOptionSymbols ||
            descriptor.ProjectionKind != SecurityTermsProjectionKind.Specialized ||
            !TryBuildOptionProjection(record, out var projection))
        {
            await DeleteOptionProjectionTablesAsync(connection, transaction, record.SecurityId, ct).ConfigureAwait(false);
            return;
        }

        await UpsertOptionContractProjectionAsync(connection, transaction, projection, ct).ConfigureAwait(false);
        await UpsertOptionSeriesProjectionAsync(connection, transaction, projection, ct).ConfigureAwait(false);
        await UpsertOptionLifecycleProjectionAsync(connection, transaction, projection, ct).ConfigureAwait(false);
        await UpsertOptionAliasProjectionAsync(connection, transaction, projection, record.Aliases, ct).ConfigureAwait(false);
    }

    private async Task SaveCheckpointCoreAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction? transaction,
        string projectionName,
        long lastGlobalSequence,
        CancellationToken ct)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText =
            $"""
            insert into {Qualified("projection_checkpoint")} as retained (
                projection_name, last_global_sequence, updated_at)
            values (
                @projection_name, @last_global_sequence, @updated_at)
            on conflict (projection_name) do update set
                last_global_sequence = greatest(retained.last_global_sequence, excluded.last_global_sequence),
                updated_at = excluded.updated_at;
            """;
        command.Parameters.AddWithValue("projection_name", projectionName);
        command.Parameters.AddWithValue("last_global_sequence", lastGlobalSequence);
        command.Parameters.AddWithValue("updated_at", DateTime.UtcNow);
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    private async Task DeleteOptionProjectionTablesAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        Guid securityId,
        CancellationToken ct)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = $"delete from {Qualified(OptionContractProjectionTable)} where security_id = @security_id;";
        command.Parameters.AddWithValue("security_id", securityId);
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    private static SecurityProjectionRecord ReadCurrentProjection(NpgsqlDataReader reader)
        => new(
            reader.GetGuid(0),
            reader.GetString(1),
            SecurityMasterEnumReads.ParseOrFallback(reader.GetString(2), SecurityStatusDto.Unknown),
            reader.GetString(3),
            reader.GetString(4),
            reader.GetString(5),
            reader.GetString(6),
            JsonDocument.Parse(reader.GetString(7)).RootElement.Clone(),
            JsonDocument.Parse(reader.GetString(8)).RootElement.Clone(),
            JsonDocument.Parse(reader.GetString(9)).RootElement.Clone(),
            reader.GetInt64(10),
            new DateTimeOffset(reader.GetDateTime(11), TimeSpan.Zero),
            reader.IsDBNull(12) ? null : new DateTimeOffset(reader.GetDateTime(12), TimeSpan.Zero),
            Array.Empty<SecurityIdentifierDto>(),
            Array.Empty<SecurityAliasDto>());

    private static SecurityIdentifierDto ReadCurrentIdentifier(NpgsqlDataReader reader)
    {
        // Read-tolerant: an identifier kind written by a newer node degrades to Unknown so the
        // row (and every other identifier on the security) stays readable.
        var kind = SecurityMasterEnumReads.ParseOrFallback(reader.GetString(0), SecurityIdentifierKind.Unknown);
        var value = reader.GetString(1);
        var provider = reader.IsDBNull(5) ? null : reader.GetString(5);
        var normalizedValue = reader.IsDBNull(6)
            ? SecurityIdentifierNormalizer.NormalizeValue(kind, value)
            : reader.GetString(6);
        var normalizedProvider = reader.IsDBNull(7)
            ? SecurityIdentifierNormalizer.NormalizeProvider(provider)
            : reader.GetString(7);
        return new SecurityIdentifierDto(
            kind,
            value,
            reader.GetBoolean(2),
            new DateTimeOffset(reader.GetDateTime(3), TimeSpan.Zero),
            reader.IsDBNull(4) ? null : new DateTimeOffset(reader.GetDateTime(4), TimeSpan.Zero),
            provider,
            normalizedValue,
            normalizedProvider);
    }

    private static SecurityAliasDto ReadCurrentAlias(NpgsqlDataReader reader, Guid securityId)
        => new(
            reader.GetGuid(0),
            securityId,
            reader.GetString(1),
            reader.GetString(2),
            reader.IsDBNull(3) ? null : reader.GetString(3),
            SecurityMasterEnumReads.ParseOrFallback(reader.GetString(4), SecurityAliasScope.Unknown),
            reader.IsDBNull(5) ? null : reader.GetString(5),
            reader.GetString(6),
            new DateTimeOffset(reader.GetDateTime(7), TimeSpan.Zero),
            new DateTimeOffset(reader.GetDateTime(8), TimeSpan.Zero),
            reader.IsDBNull(9) ? null : new DateTimeOffset(reader.GetDateTime(9), TimeSpan.Zero),
            reader.GetBoolean(10));

    private async Task<SecurityProjectionRecord?> GetProjectionCoreAsync(NpgsqlConnection connection, Guid securityId, CancellationToken ct)
    {
        await using var command = connection.CreateCommand();
        command.CommandText =
            $"""
            select security_id,
                   asset_class,
                   status,
                   display_name,
                   currency,
                   primary_identifier_kind,
                   primary_identifier_value,
                   common_terms::text,
                   asset_specific_terms::text,
                   provenance::text,
                   version,
                   effective_from,
                   effective_to
            from {Qualified("securities")}
            where security_id = @security_id;
            """;
        command.Parameters.AddWithValue("security_id", securityId);

        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        if (!await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            return null;
        }

        var projection = ReadCurrentProjection(reader);
        await reader.CloseAsync().ConfigureAwait(false);

        var identifiers = await LoadIdentifiersAsync(connection, securityId, ct).ConfigureAwait(false);
        var aliases = await LoadAliasesAsync(connection, securityId, ct).ConfigureAwait(false);
        return projection with { Identifiers = identifiers, Aliases = aliases };
    }

    private async Task<IReadOnlyList<SecurityIdentifierDto>> LoadIdentifiersAsync(NpgsqlConnection connection, Guid securityId, CancellationToken ct)
    {
        await using var command = connection.CreateCommand();
        command.CommandText =
            $"""
            select identifier_kind, identifier_value, is_primary, valid_from, valid_to, provider,
                   normalized_identifier_value, normalized_provider
            from {Qualified("security_identifiers")}
            where security_id = @security_id
            order by is_primary desc, identifier_kind, identifier_value;
            """;
        command.Parameters.AddWithValue("security_id", securityId);

        var results = new List<SecurityIdentifierDto>();
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            results.Add(ReadCurrentIdentifier(reader));
        }

        return results;
    }

    private async Task<long> ReadAliasRevisionStampAsync(NpgsqlConnection connection, Guid securityId, CancellationToken ct)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = $"select count(*) from {Qualified("security_alias_revisions")} where security_id = @security_id;";
        command.Parameters.AddWithValue("security_id", securityId);
        return (long)(await command.ExecuteScalarAsync(ct).ConfigureAwait(false))!;
    }

    /// <summary>
    /// Reads the current aliases as a <see cref="SecurityAliasSnapshot"/>. The revision stamp is read
    /// first: an alias write committing between the two reads leaves the stamp older than the rows,
    /// which a later projection replacement treats as stale (it keeps the rows) rather than current.
    /// </summary>
    private async Task<SecurityAliasSnapshot> LoadAliasesAsync(NpgsqlConnection connection, Guid securityId, CancellationToken ct)
    {
        var revisionStamp = await ReadAliasRevisionStampAsync(connection, securityId, ct).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText =
            $"""
            select alias_id, alias_kind, alias_value, provider, scope, reason,
                   created_by, created_at, valid_from, valid_to, is_enabled
            from {Qualified("security_aliases")}
            where security_id = @security_id
            order by alias_kind, alias_value;
            """;
        command.Parameters.AddWithValue("security_id", securityId);

        var results = new List<SecurityAliasDto>();
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            results.Add(ReadCurrentAlias(reader, securityId));
        }

        return new SecurityAliasSnapshot(results, revisionStamp);
    }

    private async Task<Guid?> ResolveSecurityIdAsync(
        NpgsqlConnection connection,
        SecurityIdentifierKind kind,
        string value,
        string? provider,
        DateTimeOffset asOfUtc,
        bool includeInactive,
        CancellationToken ct)
    {
        var identifierKind = kind.ToString();
        var normalizedIdentifierValue = SecurityIdentifierNormalizer.NormalizeValue(kind, value);
        var normalizedProvider = ToNullableString(SecurityIdentifierNormalizer.NormalizeProvider(provider));
        if (normalizedIdentifierValue.Length == 0)
        {
            return null;
        }

        foreach (var sql in new[]
        {
            $"""
            select s.security_id
            from {Qualified("security_identifiers")} i
            join {Qualified("securities")} s on s.security_id = i.security_id
            where i.identifier_kind = @identifier_kind
              and i.normalized_identifier_value = @normalized_identifier_value
              and ((@normalized_provider is null and i.normalized_provider is null) or i.normalized_provider = @normalized_provider)
              and i.valid_from <= @as_of
              and (i.valid_to is null or i.valid_to > @as_of)
              and (@include_inactive = true or s.status = 'Active')
            order by i.is_primary desc, i.valid_from desc, i.security_id
            limit 1;
            """,
            $"""
            select s.security_id
            from {Qualified("security_aliases")} a
            join {Qualified("securities")} s on s.security_id = a.security_id
            where lower(a.alias_kind) = lower(@identifier_kind)
              and a.normalized_alias_value = @normalized_identifier_value
              and ((@normalized_provider is null and a.normalized_provider is null) or a.normalized_provider = @normalized_provider)
              and a.valid_from <= @as_of
              and (a.valid_to is null or a.valid_to > @as_of)
              and a.is_enabled = true
              and (@include_inactive = true or s.status = 'Active')
            order by a.valid_from desc, a.security_id
            limit 1;
            """,
            $"""
            select s.security_id
            from {Qualified("securities")} s
            where s.primary_identifier_kind = @identifier_kind
              and s.normalized_primary_identifier_value = @normalized_identifier_value
              and @normalized_provider is null
              and not exists (
                  select 1
                  from {Qualified("security_identifiers")} i
                  where i.security_id = s.security_id
                    and i.identifier_kind = @identifier_kind
                    and i.normalized_identifier_value = @normalized_identifier_value)
              and (@include_inactive = true or s.status = 'Active')
            order by s.security_id
            limit 1;
            """
        })
        {
            await using var command = connection.CreateCommand();
            command.CommandText = sql;
            command.Parameters.AddWithValue("identifier_kind", identifierKind);
            command.Parameters.AddWithValue("normalized_identifier_value", normalizedIdentifierValue);
            command.Parameters.Add(new NpgsqlParameter("normalized_provider", NpgsqlTypes.NpgsqlDbType.Text) { Value = (object?)normalizedProvider ?? DBNull.Value });
            command.Parameters.AddWithValue("as_of", asOfUtc.UtcDateTime);
            command.Parameters.AddWithValue("include_inactive", includeInactive);

            var result = await command.ExecuteScalarAsync(ct).ConfigureAwait(false);
            if (result is Guid guid)
            {
                return guid;
            }
        }

        return null;
    }

    public bool HasCompleteIdentityClaims => true;

    /// <inheritdoc />
    public Task<IReadOnlyList<SecurityIdentityClaim>> FindExactIdentityClaimsAsync(
        SecurityIdentifierKind kind, string value, string? provider, DateTimeOffset asOfUtc,
        bool ignoreValidityWindow = false, CancellationToken ct = default)
        => LoadIdentityClaimsAsync(kind, value, provider, asOfUtc, asOfUtc, ignoreValidityWindow, ct, exactProvider: true);


    /// <inheritdoc />
    public async Task<IReadOnlyList<SecurityIdentityClaim>> FindIdentityClaimsAsync(
        SecurityIdentifierKind kind,
        string value,
        string? provider,
        DateTimeOffset asOfUtc,
        bool ignoreValidityWindow = false,
        CancellationToken ct = default)
    {
        var windows = await LoadClaimWindowsAsync(kind, value, SecurityIdentifierNormalizer.IsProviderScoped(kind), provider, ct).ConfigureAwait(false);
        return ignoreValidityWindow ? SecurityIdentityClaims.AtAnyTime(windows) : SecurityIdentityClaims.InWindow(windows, asOfUtc, asOfUtc);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<SecurityIdentityClaim>?> FindTickerOwnersAsync(
        string ticker, DateTimeOffset from, DateTimeOffset through, CancellationToken ct = default)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(through, from);
        return SecurityIdentityClaims.InWindow(
            await LoadClaimWindowsAsync(SecurityIdentifierKind.Ticker, ticker, scoped: false, provider: null, ct).ConfigureAwait(false), from, through);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<SecurityIdentityClaimWindow>?> FindIdentityClaimWindowsAsync(
        SecurityIdentifierKind kind, string value, string? provider, CancellationToken ct = default)
        => await LoadClaimWindowsAsync(kind, value, SecurityIdentifierNormalizer.IsProviderScoped(kind), provider, ct).ConfigureAwait(false);

    /// <inheritdoc />
    public async Task<IReadOnlyList<Guid>> FindMergedSecurityIdsAsync(Guid securityId, CancellationToken ct = default)
    {
        await using var connection = await OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        // Walked in both directions. "union" drops ids already found, so a malformed cycle still ends.
        command.CommandText = $"""
            with recursive same as (
                select @security_id::uuid as id
                union
                select case when r.retired_security_id = same.id then r.survivor_security_id else r.retired_security_id end
                from same
                join {Qualified("security_master_redirects")} r on same.id in (r.retired_security_id, r.survivor_security_id)
            )
            select id from same where id <> @security_id order by id;
            """;
        command.Parameters.AddWithValue("security_id", securityId);
        var ids = new List<Guid>();
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
            ids.Add(reader.GetGuid(0));
        return ids;
    }

    /// <summary>
    /// Every recorded window of one identifier, with what is needed to judge it: whether and when the security
    /// ended, what it was merged into, and whether it carried another value before.
    /// </summary>
    /// <param name="scoped">
    /// Provider is identity only for provider-scoped kinds. A Polygon- or EDGAR-ingested ticker stores its feed
    /// as provider, and a provider-less consumer (order admission, backtest corporate-action adjustment) must
    /// still find it.
    /// </param>
    private async Task<IReadOnlyList<SecurityIdentityClaimWindow>> LoadClaimWindowsAsync(
        SecurityIdentifierKind kind, string value, bool scoped, string? provider, CancellationToken ct)
    {
        var normalizedIdentifierValue = SecurityIdentifierNormalizer.NormalizeValue(kind, value);
        if (normalizedIdentifierValue.Length == 0)
        {
            return [];
        }

        var normalizedProvider = scoped
            ? ToNullableString(SecurityIdentifierNormalizer.NormalizeProvider(provider))
            : null;

        await using var lease = await PostgresSecurityMasterMutation.OpenConnectionAsync(_options, ct).ConfigureAwait(false);
        await using var command = lease.Connection.CreateCommand();
        command.CommandText = $"""
            with recursive claims as (
                select i.security_id, i.valid_from, i.valid_to
                from {Qualified("security_identifiers")} i
                where i.identifier_kind = @identifier_kind
                  and i.normalized_identifier_value = @normalized_identifier_value
                  and (@scoped = false or i.normalized_provider is not distinct from @normalized_provider)
                union all
                select a.security_id, a.valid_from, a.valid_to
                from {Qualified("security_aliases")} a
                where lower(a.alias_kind) = lower(@identifier_kind)
                  and a.normalized_alias_value = @normalized_identifier_value
                  and (@scoped = false or a.normalized_provider is not distinct from @normalized_provider)
                  and a.is_enabled = true
                union all
                select p.security_id, null, null
                from {Qualified("securities")} p
                where lower(p.primary_identifier_kind) = lower(@identifier_kind)
                  and p.normalized_primary_identifier_value = @normalized_identifier_value
                  and (@scoped = false or @normalized_provider is null)
                  and not exists (
                      select 1
                      from {Qualified("security_identifiers")} x
                      where x.security_id = p.security_id
                        and x.identifier_kind = @identifier_kind
                        and x.normalized_identifier_value = @normalized_identifier_value)
            ),
            merged as (
                select r.retired_security_id as origin, r.survivor_security_id as survivor, 1 as depth
                from {Qualified("security_master_redirects")} r
                where r.retired_security_id in (select security_id from claims)
                union all
                select m.origin, r.survivor_security_id, m.depth + 1
                from merged m
                join {Qualified("security_master_redirects")} r on r.retired_security_id = m.survivor
                where m.depth < {ISecurityMasterRedirectStore.MaxRedirectDepth}
            )
            select c.security_id, s.status = 'Active', c.valid_from, c.valid_to,
                   case when s.status <> 'Active' then s.effective_to end,
                   v.survivor, v.is_active,
                   exists (
                       select 1
                       from {Qualified("security_identifiers")} o
                       where o.security_id = c.security_id
                         and o.identifier_kind = @identifier_kind
                         and o.normalized_identifier_value <> @normalized_identifier_value
                         and o.valid_from < c.valid_from)
            from claims c
            join {Qualified("securities")} s on s.security_id = c.security_id
            left join lateral (
                select m.survivor, t.status = 'Active' as is_active
                from merged m
                join {Qualified("securities")} t on t.security_id = m.survivor
                where m.origin = c.security_id
                order by m.depth desc
                limit 1
            ) v on true
            order by c.security_id, c.valid_from nulls first;
            """;
        command.Parameters.AddWithValue("identifier_kind", kind.ToString());
        command.Parameters.AddWithValue("normalized_identifier_value", normalizedIdentifierValue);
        command.Parameters.AddWithValue("scoped", scoped);
        command.Parameters.Add(new NpgsqlParameter("normalized_provider", NpgsqlTypes.NpgsqlDbType.Text) { Value = (object?)normalizedProvider ?? DBNull.Value });

        var windows = new List<SecurityIdentityClaimWindow>();
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            windows.Add(new SecurityIdentityClaimWindow(reader.GetGuid(0), reader.GetBoolean(1), Instant(2), Instant(3))
            {
                SecurityEndedAt = Instant(4),
                MergedInto = reader.IsDBNull(5) ? null : new SecurityIdentityClaim(reader.GetGuid(5), reader.GetBoolean(6)),
                FollowsAnotherValue = reader.GetBoolean(7)
            });
        }

        return windows;

        DateTimeOffset? Instant(int ordinal) => reader.IsDBNull(ordinal) ? null : new DateTimeOffset(reader.GetDateTime(ordinal), TimeSpan.Zero);
    }

    // Overlap checks reserve the exact source owner under the ambient mutation lock.
    // A pricing redirect must never transfer or suppress another owner's legal claim.
    private async Task<IReadOnlyList<SecurityIdentityClaim>> LoadIdentityClaimsAsync(
        SecurityIdentifierKind kind, string value, string? provider, DateTimeOffset from,
        DateTimeOffset through, bool ignoreValidityWindow, CancellationToken ct, bool throughExclusive = false,
        bool exactProvider = false)
    {
        var normalizedIdentifierValue = SecurityIdentifierNormalizer.NormalizeValue(kind, value);
        if (normalizedIdentifierValue.Length == 0)
        {
            return [];
        }

        // A canonical lookup treats provider as provenance for global identifiers.
        // An exact lookup restricts both identifiers and aliases to the requested source.
        var scoped = exactProvider || SecurityIdentifierNormalizer.IsProviderScoped(kind);
        var normalizedProvider = scoped
            ? ToNullableString(SecurityIdentifierNormalizer.NormalizeProvider(provider))
            : null;

        await using var lease = await PostgresSecurityMasterMutation.OpenConnectionAsync(_options, ct).ConfigureAwait(false);
        await using var command = lease.Connection.CreateCommand();
        command.CommandText = $"""
            select s.security_id, s.status = 'Active' as is_active
            from (
                select i.security_id
                from {Qualified("security_identifiers")} i
                where i.identifier_kind = @identifier_kind
                  and i.normalized_identifier_value = @normalized_identifier_value
                  and (@scoped = false or i.normalized_provider is not distinct from @normalized_provider)
                  and (@ignore_window or (i.valid_from {(throughExclusive ? "<" : "<=")} @through and (i.valid_to is null or i.valid_to > @window_start)))
                union
                select a.security_id
                from {Qualified("security_aliases")} a
                where lower(a.alias_kind) = lower(@identifier_kind)
                  and a.normalized_alias_value = @normalized_identifier_value
                  and (@scoped = false or a.normalized_provider is not distinct from @normalized_provider)
                  and a.is_enabled = true
                  and (@ignore_window or (a.valid_from {(throughExclusive ? "<" : "<=")} @through and (a.valid_to is null or a.valid_to > @window_start)))
                union
                select p.security_id
                from {Qualified("securities")} p
                where lower(p.primary_identifier_kind) = lower(@identifier_kind)
                  and p.normalized_primary_identifier_value = @normalized_identifier_value
                  and (@scoped = false or @normalized_provider is null)
                  and not exists (
                      select 1
                      from {Qualified("security_identifiers")} x
                      where x.security_id = p.security_id
                        and x.identifier_kind = @identifier_kind
                        and x.normalized_identifier_value = @normalized_identifier_value)
            ) c
            join {Qualified("securities")} s on s.security_id = c.security_id
            order by s.security_id;
            """;
        command.Parameters.AddWithValue("identifier_kind", kind.ToString());
        command.Parameters.AddWithValue("normalized_identifier_value", normalizedIdentifierValue);
        command.Parameters.AddWithValue("scoped", scoped);
        command.Parameters.Add(new NpgsqlParameter("normalized_provider", NpgsqlTypes.NpgsqlDbType.Text) { Value = (object?)normalizedProvider ?? DBNull.Value });
        command.Parameters.AddWithValue("window_start", from.UtcDateTime);
        command.Parameters.AddWithValue("through", through.UtcDateTime);
        command.Parameters.AddWithValue("ignore_window", ignoreValidityWindow);

        var claims = new List<SecurityIdentityClaim>();
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            claims.Add(new SecurityIdentityClaim(reader.GetGuid(0), reader.GetBoolean(1)));
        }

        return claims;
    }

    private async Task<NpgsqlConnection> OpenConnectionAsync(CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(_options.ConnectionString))
        {
            throw new InvalidOperationException("SecurityMasterOptions.ConnectionString is not configured.");
        }

        var connection = new NpgsqlConnection(_options.ConnectionString);
        await connection.OpenAsync(ct).ConfigureAwait(false);
        return connection;
    }

    private string Qualified(string table) => $"{_options.Schema}.{table}";

    private async Task UpsertOptionContractProjectionAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        OptionProjectionWriteModel projection,
        CancellationToken ct)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText =
            $"""
            insert into {Qualified(OptionContractProjectionTable)} (
                contract_symbol, security_id, option_chain_id, underlying_symbol, underlying_security_id,
                put_call, strike, expiry_date, multiplier, is_adjusted, last_trading_dt, lifecycle_stat, updated_at, version)
            values (
                @contract_symbol, @security_id, @option_chain_id, @underlying_symbol, @underlying_security_id,
                @put_call, @strike, @expiry_date, @multiplier, @is_adjusted, @last_trading_dt, @lifecycle_stat, @updated_at, @version)
            on conflict (contract_symbol) do update set
                security_id = excluded.security_id,
                option_chain_id = excluded.option_chain_id,
                underlying_symbol = excluded.underlying_symbol,
                underlying_security_id = excluded.underlying_security_id,
                put_call = excluded.put_call,
                strike = excluded.strike,
                expiry_date = excluded.expiry_date,
                multiplier = excluded.multiplier,
                is_adjusted = excluded.is_adjusted,
                last_trading_dt = excluded.last_trading_dt,
                lifecycle_stat = excluded.lifecycle_stat,
                updated_at = excluded.updated_at,
                version = excluded.version;
            """;
        AddOptionProjectionParameters(command, projection);
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    private async Task UpsertOptionSeriesProjectionAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        OptionProjectionWriteModel projection,
        CancellationToken ct)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText =
            $"""
            insert into {Qualified(OptionSeriesProjectionTable)} (
                option_chain_id, contract_symbol, underlying_symbol, expiry_date, strike, put_call)
            values (
                @option_chain_id, @contract_symbol, @underlying_symbol, @expiry_date, @strike, @put_call)
            on conflict (option_chain_id, contract_symbol) do update set
                underlying_symbol = excluded.underlying_symbol,
                expiry_date = excluded.expiry_date,
                strike = excluded.strike,
                put_call = excluded.put_call;
            """;
        command.Parameters.AddWithValue("option_chain_id", projection.OptionChainId);
        command.Parameters.AddWithValue("contract_symbol", projection.ContractSymbol);
        command.Parameters.AddWithValue("underlying_symbol", projection.UnderlyingSymbol);
        command.Parameters.AddWithValue("expiry_date", projection.ExpiryDate.ToDateTime(TimeOnly.MinValue));
        command.Parameters.AddWithValue("strike", projection.Strike);
        command.Parameters.AddWithValue("put_call", projection.PutCall);
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    private async Task UpsertOptionLifecycleProjectionAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        OptionProjectionWriteModel projection,
        CancellationToken ct)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText =
            $"""
            insert into {Qualified(OptionLifecycleProjectionTable)} (
                contract_symbol, lifecycle_stat, listed_at, last_trading_dt, expiry_date, version)
            values (
                @contract_symbol, @lifecycle_stat, @listed_at, @last_trading_dt, @expiry_date, @version)
            on conflict (contract_symbol) do update set
                lifecycle_stat = excluded.lifecycle_stat,
                last_trading_dt = excluded.last_trading_dt,
                expiry_date = excluded.expiry_date,
                version = excluded.version;
            """;
        command.Parameters.AddWithValue("contract_symbol", projection.ContractSymbol);
        command.Parameters.AddWithValue("lifecycle_stat", projection.LifecycleStat);
        command.Parameters.AddWithValue("listed_at", projection.ListedAt.UtcDateTime);
        command.Parameters.AddWithValue("last_trading_dt", (object?)projection.LastTradingDate?.ToDateTime(TimeOnly.MinValue) ?? DBNull.Value);
        command.Parameters.AddWithValue("expiry_date", projection.ExpiryDate.ToDateTime(TimeOnly.MinValue));
        command.Parameters.AddWithValue("version", projection.Version);
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    private async Task UpsertOptionAliasProjectionAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        OptionProjectionWriteModel projection,
        IReadOnlyList<SecurityAliasDto> aliases,
        CancellationToken ct)
    {
        await using (var delete = connection.CreateCommand())
        {
            delete.Transaction = transaction;
            delete.CommandText = $"delete from {Qualified(OptionAliasProjectionTable)} where contract_symbol = @contract_symbol;";
            delete.Parameters.AddWithValue("contract_symbol", projection.ContractSymbol);
            await delete.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }

        foreach (var alias in aliases)
        {
            await using var insert = connection.CreateCommand();
            insert.Transaction = transaction;
            insert.CommandText =
                $"""
                insert into {Qualified(OptionAliasProjectionTable)} (
                    contract_symbol, alias_kind, alias_value, provider, normalized_alias)
                values (
                    @contract_symbol, @alias_kind, @alias_value, @provider, @normalized_alias);
                """;
            insert.Parameters.AddWithValue("contract_symbol", projection.ContractSymbol);
            insert.Parameters.AddWithValue("alias_kind", alias.AliasKind);
            insert.Parameters.AddWithValue("alias_value", alias.AliasValue);
            insert.Parameters.AddWithValue("provider", alias.Provider ?? string.Empty);
            insert.Parameters.AddWithValue("normalized_alias", alias.AliasValue.Trim().ToUpperInvariant());
            await insert.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
    }

    private static void AddOptionProjectionParameters(NpgsqlCommand command, OptionProjectionWriteModel projection)
    {
        command.Parameters.AddWithValue("contract_symbol", projection.ContractSymbol);
        command.Parameters.AddWithValue("security_id", projection.SecurityId);
        command.Parameters.AddWithValue("option_chain_id", projection.OptionChainId);
        command.Parameters.AddWithValue("underlying_symbol", projection.UnderlyingSymbol);
        command.Parameters.AddWithValue("underlying_security_id", (object?)projection.UnderlyingSecurityId ?? DBNull.Value);
        command.Parameters.AddWithValue("put_call", projection.PutCall);
        command.Parameters.AddWithValue("strike", projection.Strike);
        command.Parameters.AddWithValue("expiry_date", projection.ExpiryDate.ToDateTime(TimeOnly.MinValue));
        command.Parameters.AddWithValue("multiplier", projection.Multiplier);
        command.Parameters.AddWithValue("is_adjusted", projection.IsAdjusted);
        command.Parameters.AddWithValue("last_trading_dt", (object?)projection.LastTradingDate?.ToDateTime(TimeOnly.MinValue) ?? DBNull.Value);
        command.Parameters.AddWithValue("lifecycle_stat", projection.LifecycleStat);
        command.Parameters.AddWithValue("updated_at", projection.ListedAt.UtcDateTime);
        command.Parameters.AddWithValue("version", projection.Version);
    }

    private static bool TryBuildOptionProjection(SecurityProjectionRecord record, out OptionProjectionWriteModel projection)
    {
        if (!TryGetOptionalDateOnly(record.AssetSpecificTerms, "expiry", out var expiryDate) ||
            expiryDate is null)
        {
            projection = default!;
            return false;
        }

        var contractSymbol = record.PrimaryIdentifierValue.Trim().ToUpperInvariant();
        var underlyingSymbol = GetOptionalString(record.AssetSpecificTerms, "underlyingSymbol")
            ?? GetOptionalString(record.CommonTerms, "underlyingSymbol")
            ?? "UNKNOWN";

        var putCall = GetOptionalString(record.AssetSpecificTerms, "putCall") ?? "Call";
        var strike = GetOptionalDecimal(record.AssetSpecificTerms, "strike");
        var multiplier = GetOptionalDecimal(record.AssetSpecificTerms, "multiplier");

        if (strike is null || multiplier is null)
        {
            projection = default!;
            return false;
        }

        Guid? underlyingSecurityId = null;
        if (record.AssetSpecificTerms.TryGetProperty("underlyingId", out var underlyingIdEl) &&
            underlyingIdEl.ValueKind == JsonValueKind.String &&
            Guid.TryParse(underlyingIdEl.GetString(), out var parsed))
        {
            underlyingSecurityId = parsed;
        }

        var optionChainId = GetOptionalString(record.AssetSpecificTerms, "optChainId");
        if (string.IsNullOrWhiteSpace(optionChainId))
        {
            optionChainId = BuildOptionChainId(underlyingSymbol, expiryDate.Value);
        }

        var lastTradingDate = GetOptionalDateOnly(record.AssetSpecificTerms, "lastTradingDt") ?? expiryDate;
        var lifecycleStat =
            record.EffectiveTo.HasValue ? "Retired" :
            expiryDate.Value < DateOnly.FromDateTime(DateTime.UtcNow) ? "Expired" :
            "Active";

        projection = new OptionProjectionWriteModel(
            contractSymbol,
            record.SecurityId,
            optionChainId!,
            underlyingSymbol.Trim().ToUpperInvariant(),
            underlyingSecurityId,
            putCall,
            strike.Value,
            expiryDate.Value,
            multiplier.Value,
            GetOptionalBool(record.AssetSpecificTerms, "isAdjusted") ?? false,
            lastTradingDate,
            lifecycleStat,
            record.EffectiveFrom,
            record.Version);
        return true;
    }

    private static string BuildOptionChainId(string underlyingSymbol, DateOnly expiryDate)
        => $"{underlyingSymbol.Trim().ToUpperInvariant()}-{expiryDate:yyyyMMdd}";







    /// <summary>
    /// Resolves the queryable <c>swap_type</c> from the swap terms. The serializer emits swap economics
    /// as <c>legs</c> (per the Swap entry in <see cref="SecurityAssetTermsSchema"/>) and never a
    /// <c>swapType</c> field, so reading only <c>swapType</c> left the column null for every canonically
    /// serialized swap; derive it from the leg types instead, honouring an explicit <c>swapType</c> when a
    /// non-canonical payload supplies one.
    /// </summary>
    internal static string? DeriveSwapType(JsonElement assetSpecificTerms)
    {
        var explicitType = GetOptionalString(assetSpecificTerms, "swapType");
        if (!string.IsNullOrWhiteSpace(explicitType))
        {
            return explicitType;
        }

        if (!assetSpecificTerms.TryGetProperty("legs", out var legs) || legs.ValueKind != JsonValueKind.Array)
        {
            return null;
        }

        var legTypes = new List<string>();
        var hasFixed = false;
        var hasFloating = false;
        foreach (var leg in legs.EnumerateArray())
        {
            var legType = GetOptionalString(leg, "legType");
            if (string.IsNullOrWhiteSpace(legType))
            {
                continue;
            }

            legType = legType.Trim();
            var alreadySeen = false;
            foreach (var seen in legTypes)
            {
                if (string.Equals(seen, legType, StringComparison.OrdinalIgnoreCase))
                {
                    alreadySeen = true;
                    break;
                }
            }

            if (!alreadySeen)
            {
                legTypes.Add(legType);
            }

            if (string.Equals(legType, "Fixed", StringComparison.OrdinalIgnoreCase))
            {
                hasFixed = true;
            }
            else if (string.Equals(legType, "Floating", StringComparison.OrdinalIgnoreCase))
            {
                hasFloating = true;
            }
        }

        if (legTypes.Count == 0)
        {
            return null;
        }

        if (hasFixed && hasFloating)
        {
            return "FixedFloat";
        }

        if (hasFloating && !hasFixed && legTypes.Count == 1)
        {
            return "BasisFloat";
        }

        return string.Join("/", legTypes);
    }


    /// <summary>
    /// The ISO 10383 MIC of the primary listing: a well-formed <c>primaryListingMic</c> wins,
    /// otherwise <c>exchange</c> resolves through <see cref="Meridian.Contracts.Domain.MicReference"/>.
    /// Migration 048 backfills existing rows with the same rule.
    /// </summary>
    internal static string? ResolveListingMic(JsonElement commonTerms)
        => SecurityListingIdentity.ResolvePrimaryListingMic(commonTerms);

    internal static string? GetOptionalString(JsonElement json, string propertyName)
        => json.TryGetProperty(propertyName, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    /// <summary>
    /// The terms-payload family written to the <c>terms_format</c> column (migration 042): the declared
    /// <see cref="SecurityTermsEnvelope.FormatKey"/>, which migration 068's
    /// <c>ck_securities_terms_format_declared</c> requires to equal the column. The store never infers a
    /// family and never mutates the payload to add the tag — writers own stamping. An untagged payload
    /// is refused here with <see cref="SecurityTermsFormatUndeclaredException"/> (ADR-024 amendment
    /// 2026-11-13 step 5), and a declared format this node does not know with a precise reason, rather
    /// than by the check constraints.
    /// </summary>
    internal static string ResolveStorableTermsFormat(SecurityProjectionRecord record)
    {
        string format;
        try
        {
            format = SecurityTermsEnvelope.ResolveFormat(record.AssetSpecificTerms);
        }
        catch (SecurityTermsFormatUndeclaredException exception)
        {
            throw new InvalidOperationException(
                $"Security '{record.SecurityId}' ({record.AssetClass}) cannot be stored: {exception.Message}",
                exception);
        }

        if (!SecurityTermsFormats.IsKnown(format))
        {
            throw new InvalidOperationException(
                $"Security '{record.SecurityId}' ({record.AssetClass}) declares {SecurityTermsEnvelope.FormatKey} '{format}', " +
                $"which is not a storable terms format; expected one of {string.Join(", ", SecurityTermsFormats.All)}.");
        }

        return format;
    }

    private static string NormalizePrimaryIdentifierValue(SecurityProjectionRecord record)
        => Enum.TryParse<SecurityIdentifierKind>(record.PrimaryIdentifierKind, ignoreCase: true, out var kind)
            ? SecurityIdentifierNormalizer.NormalizeValue(kind, record.PrimaryIdentifierValue)
            : SecurityIdentifierNormalizer.NormalizeAliasValue(record.PrimaryIdentifierKind, record.PrimaryIdentifierValue);

    private static object ToDbNullable(string? value)
        => string.IsNullOrWhiteSpace(value) ? DBNull.Value : value;

    private static string? ToNullableString(string value)
        => string.IsNullOrWhiteSpace(value) ? null : value;

    // The value kind is checked BEFORE the value is read, matching the sibling readers above and
    // below and the registry-driven DecodeTerm in PostgresSecurityMasterStore.TermsProjection.cs.
    // JsonElement.TryGetDecimal / TryGetInt32 throw InvalidOperationException on a non-number
    // element — including the JSON null the canonical F# serializer writes for every optional term
    // the record does not carry (a security with no lotSize is an ordinary record) — and these two
    // readers serve the core `securities` upsert and every hand-written projection writer, so an
    // unchecked read could abort the whole projection transaction on a legitimate row.
    internal static decimal? GetOptionalDecimal(JsonElement json, string propertyName)
        => json.TryGetProperty(propertyName, out var value)
           && value.ValueKind == JsonValueKind.Number
           && value.TryGetDecimal(out var decimalValue)
            ? decimalValue
            : null;

    internal static int? GetOptionalInt(JsonElement json, string propertyName)
        => json.TryGetProperty(propertyName, out var value)
           && value.ValueKind == JsonValueKind.Number
           && value.TryGetInt32(out var intValue)
            ? intValue
            : null;

    internal static bool? GetOptionalBool(JsonElement json, string propertyName)
        => json.TryGetProperty(propertyName, out var value) &&
            value.ValueKind is JsonValueKind.True or JsonValueKind.False
            ? value.GetBoolean()
            : null;

    internal static JsonElement? GetOptionalObject(JsonElement json, string propertyName)
        => json.TryGetProperty(propertyName, out var value) && value.ValueKind == JsonValueKind.Object
            ? value
            : null;

    internal static DateOnly? GetOptionalDateOnly(JsonElement json, string propertyName)
        => TryGetOptionalDateOnly(json, propertyName, out var value) ? value : null;

    private static bool TryGetOptionalDateOnly(JsonElement json, string propertyName, out DateOnly? value)
    {
        if (json.TryGetProperty(propertyName, out var element) &&
            element.ValueKind == JsonValueKind.String &&
            DateOnly.TryParse(element.GetString(), out var parsed))
        {
            value = parsed;
            return true;
        }

        value = null;
        return false;
    }

    private sealed record OptionProjectionWriteModel(
        string ContractSymbol,
        Guid SecurityId,
        string OptionChainId,
        string UnderlyingSymbol,
        Guid? UnderlyingSecurityId,
        string PutCall,
        decimal Strike,
        DateOnly ExpiryDate,
        decimal Multiplier,
        bool IsAdjusted,
        DateOnly? LastTradingDate,
        string LifecycleStat,
        DateTimeOffset ListedAt,
        long Version);
}

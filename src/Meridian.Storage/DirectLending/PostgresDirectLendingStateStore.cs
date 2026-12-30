using System.Data;
using System.Text.Json;
using Meridian.Contracts.DirectLending;
using Meridian.Contracts.Tenancy;
using Meridian.Storage.Ledger;
using Npgsql;

namespace Meridian.Storage.DirectLending;

/// <summary>
/// Persists direct lending state, operational projections, publication, and workflow audit data in PostgreSQL.
/// </summary>
public sealed partial class PostgresDirectLendingStateStore : IDirectLendingStateStore, IDirectLendingOperationsStore
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    private readonly DirectLendingOptions _options;
    private readonly ITransactionalLedgerJournalStore? _ledgerJournalStore;
    private readonly IFundScopeTenantAccessor? _tenantAccessor;

    public PostgresDirectLendingStateStore(
        DirectLendingOptions options,
        ILedgerJournalStore? ledgerJournalStore = null,
        IFundScopeTenantAccessor? tenantAccessor = null)
    {
        _tenantAccessor = tenantAccessor;
        _options = options;
        _ledgerJournalStore = ledgerJournalStore as ITransactionalLedgerJournalStore;
    }

    public async Task<LoanContractDetailDto?> LoadContractProjectionAsync(Guid loanId, CancellationToken ct = default)
        => (await LoadContractProjectionsAsync([loanId], ct).ConfigureAwait(false)).GetValueOrDefault(loanId);

    public async Task<IReadOnlyDictionary<Guid, LoanContractDetailDto>> LoadContractProjectionsAsync(IReadOnlyCollection<Guid> loanIds, CancellationToken ct = default)
    {
        await using var connection = await OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText =
            $"""
            select facility_name,
                   borrower_id,
                   borrower_name,
                   legal_entity_id,
                   status,
                   effective_date,
                   activation_date,
                   close_date,
                   current_terms_version,
                   loan_id
            from {Qualified("loan_contract")}
            where loan_id = any(@loan_ids);
            """;
        command.Parameters.AddWithValue("loan_ids", loanIds.ToArray());

        // The current terms live in their own table, so they are filled in from it below.
        var headers = new List<LoanContractDetailDto>();
        await using (var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false))
        {
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                headers.Add(new LoanContractDetailDto(
                    reader.GetGuid(9),
                    reader.GetString(0),
                    new BorrowerInfoDto(
                        reader.GetGuid(1),
                        reader.GetString(2),
                        reader.IsDBNull(3) ? null : reader.GetGuid(3)),
                    ParseEnum<LoanStatus>(reader.GetString(4)),
                    DateOnly.FromDateTime(reader.GetDateTime(5)),
                    reader.IsDBNull(6) ? null : DateOnly.FromDateTime(reader.GetDateTime(6)),
                    reader.IsDBNull(7) ? null : DateOnly.FromDateTime(reader.GetDateTime(7)),
                    reader.GetInt32(8),
                    CurrentTerms: null!,
                    TermsVersions: []));
            }
        }

        var contracts = new Dictionary<Guid, LoanContractDetailDto>(headers.Count);
        if (headers.Count == 0)
        {
            return contracts;
        }

        var termsByLoan = await LoadTermsVersionProjectionsCoreAsync(
            connection, headers.Select(static header => header.LoanId).ToArray(), ct).ConfigureAwait(false);
        foreach (var header in headers)
        {
            var termsVersions = termsByLoan[header.LoanId];
            var currentTerms = termsVersions.FirstOrDefault(item => item.VersionNumber == header.CurrentTermsVersion)?.Terms;
            if (currentTerms is not null)
            {
                contracts[header.LoanId] = header with { CurrentTerms = currentTerms, TermsVersions = termsVersions };
            }
        }

        return contracts;
    }

    public async Task<IReadOnlyList<LoanTermsVersionDto>> LoadTermsVersionProjectionsAsync(Guid loanId, CancellationToken ct = default)
    {
        await using var connection = await OpenConnectionAsync(ct).ConfigureAwait(false);
        return (await LoadTermsVersionProjectionsCoreAsync(connection, [loanId], ct).ConfigureAwait(false))[loanId];
    }

    public async Task<IReadOnlyList<DrawdownLotDto>> LoadDrawdownLotProjectionsAsync(Guid loanId, CancellationToken ct = default)
    {
        await using var connection = await OpenConnectionAsync(ct).ConfigureAwait(false);
        return (await LoadDrawdownLotsCoreAsync(connection, [loanId], ct).ConfigureAwait(false))[loanId];
    }

    public async Task<IReadOnlyList<ServicingRevisionDto>> LoadServicingRevisionProjectionsAsync(Guid loanId, CancellationToken ct = default)
    {
        await using var connection = await OpenConnectionAsync(ct).ConfigureAwait(false);
        return (await LoadServicingRevisionsCoreAsync(connection, [loanId], ct).ConfigureAwait(false))[loanId];
    }

    public async Task<IReadOnlyList<DailyAccrualEntryDto>> LoadAccrualEntryProjectionsAsync(Guid loanId, CancellationToken ct = default)
    {
        await using var connection = await OpenConnectionAsync(ct).ConfigureAwait(false);
        return (await LoadAccrualEntriesCoreAsync(connection, [loanId], ct).ConfigureAwait(false))[loanId];
    }

    public async Task<LoanServicingStateDto?> LoadServicingProjectionAsync(Guid loanId, CancellationToken ct = default)
        => (await LoadServicingProjectionsAsync([loanId], ct).ConfigureAwait(false)).GetValueOrDefault(loanId);

    public async Task<IReadOnlyDictionary<Guid, LoanServicingStateDto>> LoadServicingProjectionsAsync(IReadOnlyCollection<Guid> loanIds, CancellationToken ct = default)
    {
        await using var connection = await OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText =
            $"""
            select status,
                   current_commitment,
                   total_drawn,
                   available_to_draw,
                   principal_outstanding,
                   interest_accrued_unpaid,
                   commitment_fee_accrued_unpaid,
                   fees_accrued_unpaid,
                   penalty_accrued_unpaid,
                   current_rate_reset_json::text,
                   last_accrual_date,
                   last_payment_date,
                   servicing_revision,
                   pik_interest_accrued_unpaid,
                   last_pik_capitalization_date,
                   prepaid_interest,
                   unapplied_cash,
                   state.servicing_json::text,
                   projection.loan_id
            from {Qualified("loan_servicing_projection")} projection
            join {Qualified("loan_state")} state on state.loan_id = projection.loan_id
            where projection.loan_id = any(@loan_ids);
            """;
        command.Parameters.AddWithValue("loan_ids", loanIds.ToArray());

        // Lots, revisions, accruals, resets and capitalizations live in their own tables, so they are
        // filled in from those below.
        var headers = new List<LoanServicingStateDto>();
        await using (var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false))
        {
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                var loanId = reader.GetGuid(18);
                var retained = JsonSerializer.Deserialize<LoanServicingStateDto>(reader.GetString(17), JsonOptions)
                    ?? throw new InvalidOperationException($"Unable to deserialize direct-lending servicing state for {loanId}.");
                headers.Add(new LoanServicingStateDto(
                    loanId,
                    ParseEnum<LoanStatus>(reader.GetString(0)),
                    reader.GetDecimal(1),
                    reader.GetDecimal(2),
                    reader.GetDecimal(3),
                    new OutstandingBalancesDto(
                        reader.GetDecimal(4),
                        reader.GetDecimal(5),
                        reader.GetDecimal(6),
                        reader.GetDecimal(7),
                        reader.GetDecimal(8),
                        PrepaidInterest: reader.GetDecimal(15),
                        UnappliedCash: reader.GetDecimal(16)),
                    DrawdownLots: [],
                    ParseNullableJson<RateResetDto>(reader.IsDBNull(9) ? null : reader.GetString(9)),
                    reader.IsDBNull(10) ? null : DateOnly.FromDateTime(reader.GetDateTime(10)),
                    reader.IsDBNull(11) ? null : DateOnly.FromDateTime(reader.GetDateTime(11)),
                    reader.GetInt64(12),
                    RevisionHistory: [],
                    AccrualEntries: [],
                    Collateral: retained.Collateral,
                    UnamortizedDiscount: retained.UnamortizedDiscount,
                    UnamortizedPremium: retained.UnamortizedPremium,
                    IsPikToggled: retained.IsPikToggled,
                    PikInterestAccruedUnpaid: reader.GetDecimal(13),
                    LastPikCapitalizationDate: reader.IsDBNull(14) ? null : DateOnly.FromDateTime(reader.GetDateTime(14))));
            }
        }

        if (headers.Count == 0)
        {
            return new Dictionary<Guid, LoanServicingStateDto>();
        }

        var found = headers.Select(static header => header.LoanId).ToArray();
        var drawdownLots = await LoadDrawdownLotsCoreAsync(connection, found, ct).ConfigureAwait(false);
        var revisions = await LoadServicingRevisionsCoreAsync(connection, found, ct).ConfigureAwait(false);
        var accrualEntries = await LoadAccrualEntriesCoreAsync(connection, found, ct).ConfigureAwait(false);
        var rateResets = await LoadRateResetHistoryCoreAsync(connection, found, ct).ConfigureAwait(false);
        var pikCapitalizations = await LoadPikCapitalizationsCoreAsync(connection, found, ct).ConfigureAwait(false);

        return headers.ToDictionary(static header => header.LoanId, header => header with
        {
            DrawdownLots = drawdownLots[header.LoanId],
            RevisionHistory = revisions[header.LoanId],
            AccrualEntries = accrualEntries[header.LoanId],
            RateResetHistory = rateResets[header.LoanId] is { Count: > 0 } resets ? resets : null,
            PikCapitalizations = pikCapitalizations[header.LoanId] is { Count: > 0 } capitalizations ? capitalizations : null
        });
    }

    public async Task<PersistedDirectLendingState?> LoadAsync(Guid loanId, CancellationToken ct = default)
        => (await LoadManyAsync([loanId], ct).ConfigureAwait(false)).GetValueOrDefault(loanId);

    public async Task<IReadOnlyDictionary<Guid, PersistedDirectLendingState>> LoadManyAsync(IReadOnlyCollection<Guid> loanIds, CancellationToken ct = default)
    {
        await using var connection = await OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText =
            $"""
            select aggregate_version,
                   contract_json::text,
                   servicing_json::text,
                   loan_id
            from {Qualified("loan_state")}
            where loan_id = any(@loan_ids);
            """;
        command.Parameters.AddWithValue("loan_ids", loanIds.ToArray());

        var states = new Dictionary<Guid, PersistedDirectLendingState>();
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            var loanId = reader.GetGuid(3);
            var contract = JsonSerializer.Deserialize<LoanContractDetailDto>(reader.GetString(1), JsonOptions)
                ?? throw new InvalidOperationException($"Unable to deserialize direct-lending contract state for {loanId}.");
            var servicing = JsonSerializer.Deserialize<LoanServicingStateDto>(reader.GetString(2), JsonOptions)
                ?? throw new InvalidOperationException($"Unable to deserialize direct-lending servicing state for {loanId}.");
            states[loanId] = new PersistedDirectLendingState(loanId, reader.GetInt64(0), contract, servicing);
        }

        return states;
    }

    public async Task<IReadOnlyList<LoanEventLineageDto>> GetHistoryAsync(Guid loanId, CancellationToken ct = default)
        => (await GetHistoriesAsync([loanId], ct).ConfigureAwait(false))[loanId];

    public async Task<IReadOnlyDictionary<Guid, IReadOnlyList<LoanEventLineageDto>>> GetHistoriesAsync(IReadOnlyCollection<Guid> loanIds, CancellationToken ct = default)
    {
        await using var connection = await OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText =
            $"""
            select event_id,
                   aggregate_version,
                   event_type,
                   event_schema_version,
                   effective_date,
                   recorded_at,
                   payload::text,
                   causation_id,
                   correlation_id,
                   command_id,
                   source_system,
                   replay_flag,
                   loan_id
            from {Qualified("loan_event")}
            where loan_id = any(@loan_ids)
            order by aggregate_version;
            """;
        return await ReadByKeyAsync(command, "loan_ids", loanIds, 12,
            static reader => new LoanEventLineageDto(
                reader.GetGuid(0),
                reader.GetInt64(1),
                reader.GetString(2),
                reader.GetInt32(3),
                reader.IsDBNull(4) ? null : DateOnly.FromDateTime(reader.GetDateTime(4)),
                new DateTimeOffset(reader.GetDateTime(5), TimeSpan.Zero),
                reader.GetString(6),
                reader.IsDBNull(7) ? null : reader.GetGuid(7),
                reader.IsDBNull(8) ? null : reader.GetGuid(8),
                reader.IsDBNull(9) ? null : reader.GetGuid(9),
                reader.IsDBNull(10) ? null : reader.GetString(10),
                reader.GetBoolean(11)), ct).ConfigureAwait(false);
    }

    public async Task SaveStateAsync(
        Guid loanId,
        long aggregateVersion,
        LoanContractDetailDto contract,
        LoanServicingStateDto servicing,
        CancellationToken ct = default)
    {
        await using var connection = await OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(IsolationLevel.Serializable, ct).ConfigureAwait(false);
        try
        {
            // The caller rebuilt this state from an earlier read of the event log. An event committed
            // since then is not in it, and saving it would take the served balance backwards.
            if (await LoadLatestEventVersionAsync(connection, transaction, loanId, ct).ConfigureAwait(false) > aggregateVersion)
                throw LoanChanged(loanId);

            await UpsertStateAsync(connection, transaction, loanId, aggregateVersion, contract, servicing, ct).ConfigureAwait(false);
            await UpsertNormalizedProjectionAsync(connection, transaction, loanId, aggregateVersion, contract, servicing, ct).ConfigureAwait(false);
            await MaybeInsertSnapshotAsync(connection, transaction, loanId, aggregateVersion, contract, servicing, forceSnapshot: true, ct).ConfigureAwait(false);
            await transaction.CommitAsync(ct).ConfigureAwait(false);
        }
        catch (PostgresException exception) when (exception.SqlState == PostgresErrorCodes.SerializationFailure)
        {
            throw LoanChanged(loanId);
        }
    }

    private static DirectLendingCommandException LoanChanged(Guid loanId)
        => new(new DirectLendingCommandError(
            DirectLendingErrorCode.ConcurrencyConflict,
            $"Loan '{loanId}' was changed by another request. Reload it and try again."));

    private async Task<long> LoadLatestEventVersionAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, Guid loanId, CancellationToken ct)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = $"select coalesce(max(aggregate_version), 0) from {Qualified("loan_event")} where loan_id = @loan_id;";
        command.Parameters.AddWithValue("loan_id", loanId);
        return (long)(await command.ExecuteScalarAsync(ct).ConfigureAwait(false) ?? 0L);
    }

    public async Task SaveAsync(
        Guid loanId,
        long expectedVersion,
        long nextVersion,
        LoanContractDetailDto contract,
        LoanServicingStateDto servicing,
        string eventType,
        int eventSchemaVersion,
        DateOnly? effectiveDate,
        JsonDocument payload,
        DirectLendingEventWriteMetadata metadata,
        DirectLendingPersistenceBatch? persistenceBatch,
        IReadOnlyList<LedgerJournalEntryWrite>? ledgerJournalEntries,
        Guid eventId,
        CancellationToken ct = default)
    {
        using var admission = ledgerJournalEntries is { Count: > 0 }
            ? await LedgerPostingAdmission.EnterAsync(_options.ConnectionString, LedgerPostingAdmission.LongestWait, ct).ConfigureAwait(false)
            : null;
        await using var connection = await OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(IsolationLevel.Serializable, ct).ConfigureAwait(false);

        var claim = metadata.Remittance;
        if (claim is not null && (claim.CommandId != metadata.CommandId || claim.LoanId != loanId || claim.EventType != eventType))
            throw RemittanceConflict();

        if (metadata.CommandId is Guid commandId)
        {
            var duplicateStatus = await GetDuplicateCommandStatusAsync(connection, transaction, loanId, commandId, eventType, payload, ct).ConfigureAwait(false);
            if (duplicateStatus is DuplicateCommandStatus.Matching)
            {
                if (claim is not null)
                    await RequireRemittanceReplayAsync(connection, transaction, claim, ct).ConfigureAwait(false);

                await transaction.CommitAsync(ct).ConfigureAwait(false);
                return;
            }

            if (duplicateStatus is DuplicateCommandStatus.Mismatched)
            {
                throw new DirectLendingCommandException(
                    new DirectLendingCommandError(
                        DirectLendingErrorCode.Conflict,
                        $"Direct lending command id {commandId} was already used for a different mutation on loan {loanId}."));
            }
        }

        if (claim is not null)
        {
            if (metadata.ReplayFlag || ledgerJournalEntries is not { Count: > 0 } || persistenceBatch?.OutboxMessages is not { Count: > 0 })
                throw new DirectLendingCommandException(new DirectLendingCommandError(DirectLendingErrorCode.Validation,
                    "Remittance posting requires an originating journal and transactional outbox."));

            if (ledgerJournalEntries.Any(entry => entry.AggregateId != loanId || entry.SourceEventId != eventId ||
                claim.LedgerBookId is Guid book && (entry.LedgerBookId != book || entry.PostingCommand?.LedgerBookId != book)))
                throw RemittanceConflict();

            await ConsumeRemittanceClaimAsync(connection, transaction, claim, contract, expectedVersion, ct).ConfigureAwait(false);
        }

        var currentVersion = await LoadCurrentVersionAsync(connection, transaction, loanId, ct).ConfigureAwait(false);
        if (currentVersion != expectedVersion)
        {
            throw new DirectLendingCommandException(
                new DirectLendingCommandError(
                    DirectLendingErrorCode.ConcurrencyConflict,
                    $"Direct lending aggregate version conflict for {loanId}. Expected {expectedVersion}, actual {currentVersion}."));
        }

        await using var postingAuthority = ledgerJournalEntries is { Count: > 0 } && _ledgerJournalStore is not null
            ? await _ledgerJournalStore.AcquirePostingAuthorityAsync(connection, transaction, ledgerJournalEntries, ct).ConfigureAwait(false)
            : EmptyLedgerAuthorityLease.Instance;
        await UpsertStateAsync(connection, transaction, loanId, nextVersion, contract, servicing, ct).ConfigureAwait(false);
        await UpsertNormalizedProjectionAsync(connection, transaction, loanId, nextVersion, contract, servicing, ct).ConfigureAwait(false);
        await AppendEventAsync(connection, transaction, loanId, nextVersion, eventType, eventSchemaVersion, effectiveDate, payload, metadata, eventId, ct).ConfigureAwait(false);
        await PersistBatchArtifactsAsync(connection, transaction, loanId, eventId, persistenceBatch, claim is not null, ct).ConfigureAwait(false);
        await AppendLedgerJournalEntriesAsync(connection, transaction, ledgerJournalEntries, ct).ConfigureAwait(false);
        await MaybeInsertSnapshotAsync(connection, transaction, loanId, nextVersion, contract, servicing, forceSnapshot: false, ct).ConfigureAwait(false);
        if (claim is not null)
            await RecordRemittanceReceiptAsync(connection, transaction, claim, eventId, ct).ConfigureAwait(false);

        await transaction.CommitAsync(ct).ConfigureAwait(false);
    }

    private async Task<DuplicateCommandStatus> GetDuplicateCommandStatusAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        Guid loanId,
        Guid commandId,
        string eventType,
        JsonDocument payload,
        CancellationToken ct)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText =
            $"""
            select event_type,
                   payload::text
            from {Qualified("loan_event")}
            where loan_id = @loan_id
              and command_id = @command_id
            limit 1;
            """;
        command.Parameters.AddWithValue("loan_id", loanId);
        command.Parameters.AddWithValue("command_id", commandId);

        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        if (!await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            return DuplicateCommandStatus.None;
        }

        var existingEventType = reader.GetString(0);
        var existingPayloadJson = reader.GetString(1);
        using var existingPayload = JsonDocument.Parse(existingPayloadJson);

        return string.Equals(existingEventType, eventType, StringComparison.Ordinal) &&
               JsonElement.DeepEquals(existingPayload.RootElement, payload.RootElement)
            ? DuplicateCommandStatus.Matching
            : DuplicateCommandStatus.Mismatched;
    }

    private enum DuplicateCommandStatus
    {
        None = 0,
        Matching = 1,
        Mismatched = 2
    }

    private async Task AppendLedgerJournalEntriesAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        IReadOnlyList<LedgerJournalEntryWrite>? ledgerJournalEntries,
        CancellationToken ct)
    {
        if (ledgerJournalEntries is null || ledgerJournalEntries.Count == 0)
        {
            return;
        }

        if (_ledgerJournalStore is null)
        {
            throw new InvalidOperationException("Direct lending ledger postings require an ITransactionalLedgerJournalStore registration.");
        }

        foreach (var entry in ledgerJournalEntries)
        {
            await _ledgerJournalStore.AppendAsync(connection, transaction, entry, ct).ConfigureAwait(false);
        }
    }

    private async Task UpsertStateAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        Guid loanId,
        long nextVersion,
        LoanContractDetailDto contract,
        LoanServicingStateDto servicing,
        CancellationToken ct)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText =
            $"""
            insert into {Qualified("loan_state")} (
                loan_id,
                aggregate_version,
                contract_json,
                servicing_json,
                updated_at)
            values (
                @loan_id,
                @aggregate_version,
                cast(@contract_json as jsonb),
                cast(@servicing_json as jsonb),
                now())
            on conflict (loan_id) do update
            set aggregate_version = excluded.aggregate_version,
                contract_json = excluded.contract_json,
                servicing_json = excluded.servicing_json,
                updated_at = excluded.updated_at;
            """;
        command.Parameters.AddWithValue("loan_id", loanId);
        command.Parameters.AddWithValue("aggregate_version", nextVersion);
        command.Parameters.AddWithValue("contract_json", JsonSerializer.Serialize(contract, JsonOptions));
        command.Parameters.AddWithValue("servicing_json", JsonSerializer.Serialize(servicing, JsonOptions));
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    private async Task<Guid> AppendEventAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        Guid loanId,
        long nextVersion,
        string eventType,
        int eventSchemaVersion,
        DateOnly? effectiveDate,
        JsonDocument payload,
        DirectLendingEventWriteMetadata metadata,
        Guid eventId,
        CancellationToken ct)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText =
            $"""
            insert into {Qualified("loan_event")} (
                event_id,
                loan_id,
                aggregate_version,
                event_type,
                event_schema_version,
                effective_date,
                recorded_at,
                payload,
                causation_id,
                correlation_id,
                command_id,
                source_system,
                replay_flag)
            values (
                @event_id,
                @loan_id,
                @aggregate_version,
                @event_type,
                @event_schema_version,
                @effective_date,
                @recorded_at,
                cast(@payload as jsonb),
                @causation_id,
                @correlation_id,
                @command_id,
                @source_system,
                @replay_flag);
            """;
        command.Parameters.AddWithValue("event_id", eventId);
        command.Parameters.AddWithValue("loan_id", loanId);
        command.Parameters.AddWithValue("aggregate_version", nextVersion);
        command.Parameters.AddWithValue("event_type", eventType);
        command.Parameters.AddWithValue("event_schema_version", eventSchemaVersion);
        command.Parameters.AddWithValue("effective_date", (object?)effectiveDate ?? DBNull.Value);
        command.Parameters.AddWithValue("recorded_at", DateTimeOffset.UtcNow.UtcDateTime);
        command.Parameters.AddWithValue("payload", payload.RootElement.GetRawText());
        command.Parameters.AddWithValue("causation_id", (object?)metadata.CausationId ?? DBNull.Value);
        command.Parameters.AddWithValue("correlation_id", (object?)metadata.CorrelationId ?? DBNull.Value);
        command.Parameters.AddWithValue("command_id", (object?)metadata.CommandId ?? DBNull.Value);
        command.Parameters.AddWithValue("source_system", (object?)metadata.SourceSystem ?? DBNull.Value);
        command.Parameters.AddWithValue("replay_flag", metadata.ReplayFlag);
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        return eventId;
    }

    private async Task MaybeInsertSnapshotAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        Guid loanId,
        long aggregateVersion,
        LoanContractDetailDto contract,
        LoanServicingStateDto servicing,
        bool forceSnapshot,
        CancellationToken ct)
    {
        if (!forceSnapshot && !ShouldCreateSnapshot(aggregateVersion))
        {
            return;
        }

        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText =
            $"""
            insert into {Qualified("loan_snapshot")} (
                loan_id,
                aggregate_version,
                contract_json,
                servicing_json,
                created_at)
            values (
                @loan_id,
                @aggregate_version,
                cast(@contract_json as jsonb),
                cast(@servicing_json as jsonb),
                now())
            on conflict (loan_id, aggregate_version) do nothing;
            """;
        command.Parameters.AddWithValue("loan_id", loanId);
        command.Parameters.AddWithValue("aggregate_version", aggregateVersion);
        command.Parameters.AddWithValue("contract_json", JsonSerializer.Serialize(contract, JsonOptions));
        command.Parameters.AddWithValue("servicing_json", JsonSerializer.Serialize(servicing, JsonOptions));
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    private async Task UpsertNormalizedProjectionAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        Guid loanId,
        long aggregateVersion,
        LoanContractDetailDto contract,
        LoanServicingStateDto servicing,
        CancellationToken ct)
    {
        await UpsertContractProjectionAsync(connection, transaction, loanId, aggregateVersion, contract, ct).ConfigureAwait(false);
        await ReplaceTermsVersionsAsync(connection, transaction, loanId, contract.TermsVersions, ct).ConfigureAwait(false);
        await UpsertServicingProjectionAsync(connection, transaction, loanId, aggregateVersion, servicing, ct).ConfigureAwait(false);
        await ReplaceDrawdownLotsAsync(connection, transaction, loanId, servicing.DrawdownLots, ct).ConfigureAwait(false);
        await ReplaceServicingRevisionsAsync(connection, transaction, loanId, servicing.RevisionHistory, ct).ConfigureAwait(false);
        await ReplaceAccrualEntriesAsync(connection, transaction, loanId, servicing.AccrualEntries, ct).ConfigureAwait(false);
        await ReplaceRateResetHistoryAsync(connection, transaction, loanId, servicing.RateResetHistory, ct).ConfigureAwait(false);
        await ReplacePikCapitalizationsAsync(connection, transaction, loanId, servicing.PikCapitalizations, ct).ConfigureAwait(false);
    }

    private async Task UpsertContractProjectionAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        Guid loanId,
        long aggregateVersion,
        LoanContractDetailDto contract,
        CancellationToken ct)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText =
            $"""
            insert into {Qualified("loan_contract")} (
                loan_id,
                aggregate_version,
                facility_name,
                borrower_id,
                borrower_name,
                legal_entity_id,
                status,
                effective_date,
                activation_date,
                close_date,
                current_terms_version,
                base_currency,
                updated_at)
            values (
                @loan_id,
                @aggregate_version,
                @facility_name,
                @borrower_id,
                @borrower_name,
                @legal_entity_id,
                @status,
                @effective_date,
                @activation_date,
                @close_date,
                @current_terms_version,
                @base_currency,
                now())
            on conflict (loan_id) do update
            set aggregate_version = excluded.aggregate_version,
                facility_name = excluded.facility_name,
                borrower_id = excluded.borrower_id,
                borrower_name = excluded.borrower_name,
                legal_entity_id = excluded.legal_entity_id,
                status = excluded.status,
                effective_date = excluded.effective_date,
                activation_date = excluded.activation_date,
                close_date = excluded.close_date,
                current_terms_version = excluded.current_terms_version,
                base_currency = excluded.base_currency,
                updated_at = excluded.updated_at;
            """;
        command.Parameters.AddWithValue("loan_id", loanId);
        command.Parameters.AddWithValue("aggregate_version", aggregateVersion);
        command.Parameters.AddWithValue("facility_name", contract.FacilityName);
        command.Parameters.AddWithValue("borrower_id", contract.Borrower.BorrowerId);
        command.Parameters.AddWithValue("borrower_name", contract.Borrower.BorrowerName);
        command.Parameters.AddWithValue("legal_entity_id", (object?)contract.Borrower.LegalEntityId ?? DBNull.Value);
        command.Parameters.AddWithValue("status", contract.Status.ToString());
        command.Parameters.AddWithValue("effective_date", contract.EffectiveDate);
        command.Parameters.AddWithValue("activation_date", (object?)contract.ActivationDate ?? DBNull.Value);
        command.Parameters.AddWithValue("close_date", (object?)contract.CloseDate ?? DBNull.Value);
        command.Parameters.AddWithValue("current_terms_version", contract.CurrentTermsVersion);
        command.Parameters.AddWithValue("base_currency", contract.CurrentTerms.BaseCurrency.ToString());
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    private async Task ReplaceTermsVersionsAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        Guid loanId,
        IReadOnlyList<LoanTermsVersionDto> termsVersions,
        CancellationToken ct)
    {
        await using (var delete = connection.CreateCommand())
        {
            delete.Transaction = transaction;
            delete.CommandText = $"delete from {Qualified("loan_terms_version")} where loan_id = @loan_id;";
            delete.Parameters.AddWithValue("loan_id", loanId);
            await delete.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }

        foreach (var termsVersion in termsVersions)
        {
            await using var insert = connection.CreateCommand();
            insert.Transaction = transaction;
            insert.CommandText =
                $"""
                insert into {Qualified("loan_terms_version")} (
                    loan_id,
                    terms_version,
                    terms_hash,
                    source_action,
                    amendment_reason,
                    recorded_at,
                    origination_date,
                    maturity_date,
                    commitment_amount,
                    base_currency,
                    rate_type_kind,
                    fixed_annual_rate,
                    interest_index_name,
                    spread_bps,
                    floor_rate,
                    cap_rate,
                    day_count_basis,
                    payment_frequency,
                    amortization_type,
                    commitment_fee_rate,
                    default_rate_spread_bps,
                    prepayment_allowed,
                    covenants_json,
                    interest_only_months,
                    grace_period_days,
                    effective_rate_floor,
                    effective_rate_cap,
                    prepayment_penalty_rate,
                    pik_capitalization_json,
                    rate_reset_schedule_json, projection_version, accrual_formula_version)
                values (
                    @loan_id,
                    @terms_version,
                    @terms_hash,
                    @source_action,
                    @amendment_reason,
                    @recorded_at,
                    @origination_date,
                    @maturity_date,
                    @commitment_amount,
                    @base_currency,
                    @rate_type_kind,
                    @fixed_annual_rate,
                    @interest_index_name,
                    @spread_bps,
                    @floor_rate,
                    @cap_rate,
                    @day_count_basis,
                    @payment_frequency,
                    @amortization_type,
                    @commitment_fee_rate,
                    @default_rate_spread_bps,
                    @prepayment_allowed,
                    cast(@covenants_json as jsonb),
                    @interest_only_months,
                    @grace_period_days,
                    @effective_rate_floor,
                    @effective_rate_cap,
                    @prepayment_penalty_rate,
                    cast(@pik_capitalization_json as jsonb),
                    cast(@rate_reset_schedule_json as jsonb), @projection_version, @accrual_formula_version);
                """;
            insert.Parameters.AddWithValue("loan_id", loanId);
            insert.Parameters.AddWithValue("terms_version", termsVersion.VersionNumber);
            insert.Parameters.AddWithValue("terms_hash", termsVersion.TermsHash);
            insert.Parameters.AddWithValue("source_action", termsVersion.SourceAction);
            insert.Parameters.AddWithValue("amendment_reason", (object?)termsVersion.AmendmentReason ?? DBNull.Value);
            insert.Parameters.AddWithValue("recorded_at", termsVersion.RecordedAt.UtcDateTime);
            insert.Parameters.AddWithValue("origination_date", termsVersion.Terms.OriginationDate);
            insert.Parameters.AddWithValue("maturity_date", termsVersion.Terms.MaturityDate);
            insert.Parameters.AddWithValue("commitment_amount", termsVersion.Terms.CommitmentAmount);
            insert.Parameters.AddWithValue("base_currency", termsVersion.Terms.BaseCurrency.ToString());
            insert.Parameters.AddWithValue("rate_type_kind", termsVersion.Terms.RateTypeKind.ToString());
            insert.Parameters.AddWithValue("fixed_annual_rate", (object?)termsVersion.Terms.FixedAnnualRate ?? DBNull.Value);
            insert.Parameters.AddWithValue("interest_index_name", (object?)termsVersion.Terms.InterestIndexName ?? DBNull.Value);
            insert.Parameters.AddWithValue("spread_bps", (object?)termsVersion.Terms.SpreadBps ?? DBNull.Value);
            insert.Parameters.AddWithValue("floor_rate", (object?)termsVersion.Terms.FloorRate ?? DBNull.Value);
            insert.Parameters.AddWithValue("cap_rate", (object?)termsVersion.Terms.CapRate ?? DBNull.Value);
            insert.Parameters.AddWithValue("day_count_basis", termsVersion.Terms.DayCountBasis.ToString());
            insert.Parameters.AddWithValue("payment_frequency", termsVersion.Terms.PaymentFrequency.ToString());
            insert.Parameters.AddWithValue("amortization_type", termsVersion.Terms.AmortizationType.ToString());
            insert.Parameters.AddWithValue("commitment_fee_rate", (object?)termsVersion.Terms.CommitmentFeeRate ?? DBNull.Value);
            insert.Parameters.AddWithValue("default_rate_spread_bps", (object?)termsVersion.Terms.DefaultRateSpreadBps ?? DBNull.Value);
            insert.Parameters.AddWithValue("prepayment_allowed", termsVersion.Terms.PrepaymentAllowed);
            insert.Parameters.AddWithValue("covenants_json", (object?)termsVersion.Terms.CovenantsJson ?? "null");
            insert.Parameters.AddWithValue("interest_only_months", termsVersion.Terms.InterestOnlyMonths);
            insert.Parameters.AddWithValue("grace_period_days", (object?)termsVersion.Terms.GracePeriodDays ?? DBNull.Value);
            insert.Parameters.AddWithValue("effective_rate_floor", (object?)termsVersion.Terms.EffectiveRateFloor ?? DBNull.Value);
            insert.Parameters.AddWithValue("effective_rate_cap", (object?)termsVersion.Terms.EffectiveRateCap ?? DBNull.Value);
            insert.Parameters.AddWithValue("prepayment_penalty_rate", (object?)termsVersion.Terms.PrepaymentPenaltyRate ?? DBNull.Value);
            insert.Parameters.Add(new NpgsqlParameter("pik_capitalization_json", NpgsqlTypes.NpgsqlDbType.Text)
            {
                Value = termsVersion.Terms.PikCapitalization is { } pikPolicy ? JsonSerializer.Serialize(pikPolicy, JsonOptions) : DBNull.Value
            });
            insert.Parameters.AddWithValue("projection_version", (object?)termsVersion.Terms.ProjectionVersion ?? DBNull.Value);
            insert.Parameters.AddWithValue("accrual_formula_version", (object?)termsVersion.Terms.AccrualFormulaVersion ?? DBNull.Value);
            insert.Parameters.Add(new NpgsqlParameter("rate_reset_schedule_json", NpgsqlTypes.NpgsqlDbType.Text)
            {
                Value = termsVersion.Terms.RateResetSchedule is { } resetSchedule ? JsonSerializer.Serialize(resetSchedule, JsonOptions) : DBNull.Value
            });
            await insert.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
    }

    private async Task UpsertServicingProjectionAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        Guid loanId,
        long aggregateVersion,
        LoanServicingStateDto servicing,
        CancellationToken ct)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText =
            $"""
            insert into {Qualified("loan_servicing_projection")} (
                loan_id,
                aggregate_version,
                status,
                current_commitment,
                total_drawn,
                available_to_draw,
                principal_outstanding,
                interest_accrued_unpaid,
                commitment_fee_accrued_unpaid,
                fees_accrued_unpaid,
                penalty_accrued_unpaid,
                current_rate_reset_json,
                last_accrual_date,
                last_payment_date,
                servicing_revision,
                pik_interest_accrued_unpaid,
                last_pik_capitalization_date,
                prepaid_interest,
                unapplied_cash,
                updated_at)
            values (
                @loan_id,
                @aggregate_version,
                @status,
                @current_commitment,
                @total_drawn,
                @available_to_draw,
                @principal_outstanding,
                @interest_accrued_unpaid,
                @commitment_fee_accrued_unpaid,
                @fees_accrued_unpaid,
                @penalty_accrued_unpaid,
                cast(@current_rate_reset_json as jsonb),
                @last_accrual_date,
                @last_payment_date,
                @servicing_revision,
                @pik_interest_accrued_unpaid,
                @last_pik_capitalization_date,
                @prepaid_interest,
                @unapplied_cash,
                now())
            on conflict (loan_id) do update
            set aggregate_version = excluded.aggregate_version,
                status = excluded.status,
                current_commitment = excluded.current_commitment,
                total_drawn = excluded.total_drawn,
                available_to_draw = excluded.available_to_draw,
                principal_outstanding = excluded.principal_outstanding,
                interest_accrued_unpaid = excluded.interest_accrued_unpaid,
                commitment_fee_accrued_unpaid = excluded.commitment_fee_accrued_unpaid,
                fees_accrued_unpaid = excluded.fees_accrued_unpaid,
                penalty_accrued_unpaid = excluded.penalty_accrued_unpaid,
                current_rate_reset_json = excluded.current_rate_reset_json,
                last_accrual_date = excluded.last_accrual_date,
                last_payment_date = excluded.last_payment_date,
                servicing_revision = excluded.servicing_revision,
                pik_interest_accrued_unpaid = excluded.pik_interest_accrued_unpaid,
                last_pik_capitalization_date = excluded.last_pik_capitalization_date,
                prepaid_interest = excluded.prepaid_interest,
                unapplied_cash = excluded.unapplied_cash,
                updated_at = excluded.updated_at;
            """;
        command.Parameters.AddWithValue("loan_id", loanId);
        command.Parameters.AddWithValue("aggregate_version", aggregateVersion);
        command.Parameters.AddWithValue("status", servicing.Status.ToString());
        command.Parameters.AddWithValue("current_commitment", servicing.CurrentCommitment);
        command.Parameters.AddWithValue("total_drawn", servicing.TotalDrawn);
        command.Parameters.AddWithValue("available_to_draw", servicing.AvailableToDraw);
        command.Parameters.AddWithValue("principal_outstanding", servicing.Balances.PrincipalOutstanding);
        command.Parameters.AddWithValue("interest_accrued_unpaid", servicing.Balances.InterestAccruedUnpaid);
        command.Parameters.AddWithValue("commitment_fee_accrued_unpaid", servicing.Balances.CommitmentFeeAccruedUnpaid);
        command.Parameters.AddWithValue("fees_accrued_unpaid", servicing.Balances.FeesAccruedUnpaid);
        command.Parameters.AddWithValue("penalty_accrued_unpaid", servicing.Balances.PenaltyAccruedUnpaid);
        command.Parameters.AddWithValue("prepaid_interest", servicing.Balances.PrepaidInterest);
        command.Parameters.AddWithValue("unapplied_cash", servicing.Balances.UnappliedCash);
        command.Parameters.AddWithValue(
            "current_rate_reset_json",
            servicing.CurrentRateReset is null ? "null" : JsonSerializer.Serialize(servicing.CurrentRateReset, JsonOptions));
        command.Parameters.AddWithValue("last_accrual_date", (object?)servicing.LastAccrualDate ?? DBNull.Value);
        command.Parameters.AddWithValue("last_payment_date", (object?)servicing.LastPaymentDate ?? DBNull.Value);
        command.Parameters.AddWithValue("servicing_revision", servicing.ServicingRevision);
        command.Parameters.AddWithValue("pik_interest_accrued_unpaid", servicing.PikInterestAccruedUnpaid);
        command.Parameters.Add(new NpgsqlParameter("last_pik_capitalization_date", NpgsqlTypes.NpgsqlDbType.Date)
        {
            Value = (object?)servicing.LastPikCapitalizationDate ?? DBNull.Value
        });
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    private async Task ReplaceDrawdownLotsAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        Guid loanId,
        IReadOnlyList<DrawdownLotDto> drawdownLots,
        CancellationToken ct)
    {
        await using (var delete = connection.CreateCommand())
        {
            delete.Transaction = transaction;
            delete.CommandText = $"delete from {Qualified("drawdown_lot_projection")} where loan_id = @loan_id;";
            delete.Parameters.AddWithValue("loan_id", loanId);
            await delete.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }

        foreach (var lot in drawdownLots)
        {
            await using var insert = connection.CreateCommand();
            insert.Transaction = transaction;
            insert.CommandText =
                $"""
                insert into {Qualified("drawdown_lot_projection")} (
                    lot_id,
                    loan_id,
                    drawdown_date,
                    settle_date,
                    original_principal,
                    remaining_principal,
                    external_ref)
                values (
                    @lot_id,
                    @loan_id,
                    @drawdown_date,
                    @settle_date,
                    @original_principal,
                    @remaining_principal,
                    @external_ref);
                """;
            insert.Parameters.AddWithValue("lot_id", lot.LotId);
            insert.Parameters.AddWithValue("loan_id", loanId);
            insert.Parameters.AddWithValue("drawdown_date", lot.DrawdownDate);
            insert.Parameters.AddWithValue("settle_date", lot.SettleDate);
            insert.Parameters.AddWithValue("original_principal", lot.OriginalPrincipal);
            insert.Parameters.AddWithValue("remaining_principal", lot.RemainingPrincipal);
            insert.Parameters.AddWithValue("external_ref", (object?)lot.ExternalRef ?? DBNull.Value);
            await insert.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
    }

    private async Task ReplaceServicingRevisionsAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        Guid loanId,
        IReadOnlyList<ServicingRevisionDto> revisions,
        CancellationToken ct)
    {
        await using (var delete = connection.CreateCommand())
        {
            delete.Transaction = transaction;
            delete.CommandText = $"delete from {Qualified("servicing_revision_projection")} where loan_id = @loan_id;";
            delete.Parameters.AddWithValue("loan_id", loanId);
            await delete.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }

        foreach (var revision in revisions)
        {
            await using var insert = connection.CreateCommand();
            insert.Transaction = transaction;
            insert.CommandText =
                $"""
                insert into {Qualified("servicing_revision_projection")} (
                    loan_id,
                    revision_number,
                    revision_source_type,
                    effective_as_of_date,
                    created_at,
                    notes)
                values (
                    @loan_id,
                    @revision_number,
                    @revision_source_type,
                    @effective_as_of_date,
                    @created_at,
                    @notes);
                """;
            insert.Parameters.AddWithValue("loan_id", loanId);
            insert.Parameters.AddWithValue("revision_number", revision.RevisionNumber);
            insert.Parameters.AddWithValue("revision_source_type", revision.RevisionSourceType);
            insert.Parameters.AddWithValue("effective_as_of_date", revision.EffectiveAsOfDate);
            insert.Parameters.AddWithValue("created_at", revision.CreatedAt.UtcDateTime);
            insert.Parameters.AddWithValue("notes", revision.Notes);
            await insert.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Makes the loan's accrual projection equal to <paramref name="accrualEntries"/> in two
    /// commands. Only rows that were removed or changed are deleted, and only missing rows are
    /// inserted, so a daily accrual writes one row instead of the loan's whole history.
    /// </summary>
    private async Task ReplaceAccrualEntriesAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        Guid loanId,
        IReadOnlyList<DailyAccrualEntryDto> accrualEntries,
        CancellationToken ct)
    {
        // The casts round exactly as storing into the column does, so an unchanged row compares equal.
        const string incoming =
            """
            select accrual_entry_id,
                   accrual_date,
                   interest_amount::numeric(24,8) as interest_amount,
                   commitment_fee_amount::numeric(24,8) as commitment_fee_amount,
                   penalty_amount::numeric(24,8) as penalty_amount,
                   annual_rate_applied::numeric(18,8) as annual_rate_applied,
                   recorded_at,
                   pik_interest_amount::numeric(24,8) as pik_interest_amount,
                   pik_capitalization_deferred,
                   period_totals::jsonb as period_totals,
                   row_number() over (partition by accrual_entry_id) as occurrence
            from unnest(
                @accrual_entry_ids, @accrual_dates, @interest_amounts, @commitment_fee_amounts,
                @penalty_amounts, @annual_rates_applied, @recorded_ats, @pik_interest_amounts,
                @pik_capitalizations_deferred, @period_totals::text[])
                as source(
                    accrual_entry_id, accrual_date, interest_amount, commitment_fee_amount,
                    penalty_amount, annual_rate_applied, recorded_at, pik_interest_amount,
                    pik_capitalization_deferred, period_totals)
            """;

        await using (var delete = connection.CreateCommand())
        {
            delete.Transaction = transaction;
            delete.CommandText =
                $"""
                delete from {Qualified("accrual_entry_projection")} retained
                where retained.loan_id = @loan_id
                  and not exists (
                      select 1
                      from ({incoming}) incoming
                      where incoming.accrual_entry_id = retained.accrual_entry_id
                        and incoming.accrual_date = retained.accrual_date
                        and incoming.interest_amount = retained.interest_amount
                        and incoming.commitment_fee_amount = retained.commitment_fee_amount
                        and incoming.penalty_amount = retained.penalty_amount
                        and incoming.annual_rate_applied = retained.annual_rate_applied
                        and incoming.recorded_at = retained.recorded_at
                        and incoming.pik_interest_amount = retained.pik_interest_amount
                        and incoming.pik_capitalization_deferred = retained.pik_capitalization_deferred
                        and incoming.period_totals is not distinct from retained.period_totals);
                """;
            AddAccrualParameters(delete);
            await delete.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }

        if (accrualEntries.Count == 0)
        {
            return;
        }

        // A plain insert: an entry id held by another loan must still violate the primary key. A
        // repeated id is always inserted, even when its first occurrence is already retained, so a
        // history that lists an accrual twice fails here rather than being absorbed.
        await using var insert = connection.CreateCommand();
        insert.Transaction = transaction;
        insert.CommandText =
            $"""
            insert into {Qualified("accrual_entry_projection")} (
                accrual_entry_id,
                loan_id,
                accrual_date,
                interest_amount,
                commitment_fee_amount,
                penalty_amount,
                annual_rate_applied,
                recorded_at,
                pik_interest_amount,
                pik_capitalization_deferred, period_totals)
            select incoming.accrual_entry_id,
                   @loan_id,
                   incoming.accrual_date,
                   incoming.interest_amount,
                   incoming.commitment_fee_amount,
                   incoming.penalty_amount,
                   incoming.annual_rate_applied,
                   incoming.recorded_at,
                   incoming.pik_interest_amount,
                   incoming.pik_capitalization_deferred, incoming.period_totals
            from ({incoming}) incoming
            where incoming.occurrence > 1
               or not exists (
                select 1
                from {Qualified("accrual_entry_projection")} retained
                where retained.loan_id = @loan_id
                  and retained.accrual_entry_id = incoming.accrual_entry_id);
            """;
        AddAccrualParameters(insert);
        await insert.ExecuteNonQueryAsync(ct).ConfigureAwait(false);

        void AddAccrualParameters(NpgsqlCommand command)
        {
            command.Parameters.AddWithValue("loan_id", loanId);
            command.Parameters.AddWithValue("accrual_entry_ids", accrualEntries.Select(static entry => entry.AccrualEntryId).ToArray());
            command.Parameters.AddWithValue("accrual_dates", accrualEntries.Select(static entry => entry.AccrualDate).ToArray());
            command.Parameters.AddWithValue("interest_amounts", accrualEntries.Select(static entry => entry.InterestAmount).ToArray());
            command.Parameters.AddWithValue("commitment_fee_amounts", accrualEntries.Select(static entry => entry.CommitmentFeeAmount).ToArray());
            command.Parameters.AddWithValue("penalty_amounts", accrualEntries.Select(static entry => entry.PenaltyAmount).ToArray());
            command.Parameters.AddWithValue("annual_rates_applied", accrualEntries.Select(static entry => entry.AnnualRateApplied).ToArray());
            command.Parameters.AddWithValue("recorded_ats", accrualEntries.Select(static entry => entry.RecordedAt.UtcDateTime).ToArray());
            command.Parameters.AddWithValue("pik_interest_amounts", accrualEntries.Select(static entry => entry.PikInterestAmount).ToArray());
            command.Parameters.AddWithValue("period_totals", accrualEntries.Select(static entry =>
                entry.PeriodTotals is null ? null : JsonSerializer.Serialize(entry.PeriodTotals, JsonOptions)).ToArray());
            command.Parameters.AddWithValue("pik_capitalizations_deferred", accrualEntries.Select(static entry => entry.PikCapitalizationDeferred).ToArray());
        }
    }

    private async Task PersistBatchArtifactsAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        Guid loanId,
        Guid sourceEventId,
        DirectLendingPersistenceBatch? batch,
        bool requireNewArtifacts,
        CancellationToken ct)
    {
        if (batch is null)
        {
            return;
        }

        if (batch.CashTransactions is not null)
        {
            foreach (var row in batch.CashTransactions)
            {
                await using var insert = connection.CreateCommand();
                insert.Transaction = transaction;
                insert.CommandText =
                    $"""
                    insert into {Qualified("servicer_remittance_cash")} (
                        cash_transaction_id,
                        loan_id,
                        transaction_type,
                        effective_date,
                        transaction_date,
                        settlement_date,
                        amount,
                        currency,
                        counterparty,
                        external_ref,
                        source_event_id,
                        recorded_at)
                    values (
                        @cash_transaction_id,
                        @loan_id,
                        @transaction_type,
                        @effective_date,
                        @transaction_date,
                        @settlement_date,
                        @amount,
                        @currency,
                        @counterparty,
                        @external_ref,
                        @source_event_id,
                        now())
                    on conflict do nothing;
                    """;
                insert.Parameters.AddWithValue("cash_transaction_id", row.CashTransactionId);
                insert.Parameters.AddWithValue("loan_id", loanId);
                insert.Parameters.AddWithValue("transaction_type", row.TransactionType);
                insert.Parameters.AddWithValue("effective_date", row.EffectiveDate);
                insert.Parameters.AddWithValue("transaction_date", row.TransactionDate);
                insert.Parameters.AddWithValue("settlement_date", row.SettlementDate);
                insert.Parameters.AddWithValue("amount", row.Amount);
                insert.Parameters.AddWithValue("currency", row.Currency);
                insert.Parameters.AddWithValue("counterparty", (object?)row.Counterparty ?? DBNull.Value);
                insert.Parameters.AddWithValue("external_ref", (object?)row.ExternalRef ?? DBNull.Value);
                insert.Parameters.AddWithValue("source_event_id", sourceEventId);
                // Existing cash uniqueness also covers a shared, non-null external reference.
                // A fresh remittance must never post the loan without its own cash transaction.
                if (await insert.ExecuteNonQueryAsync(ct).ConfigureAwait(false) != 1 && requireNewArtifacts)
                    throw new DirectLendingCommandException(new DirectLendingCommandError(DirectLendingErrorCode.Conflict,
                        "A conflicting cash transaction requires reconciliation before posting this remittance."));
            }
        }

        if (batch.PaymentAllocations is not null)
        {
            foreach (var row in batch.PaymentAllocations)
            {
                await using var insert = connection.CreateCommand();
                insert.Transaction = transaction;
                insert.CommandText =
                    $"""
                    insert into {Qualified("payment_allocation")} (
                        allocation_id,
                        loan_id,
                        cash_transaction_id,
                        allocation_seq_no,
                        target_type,
                        target_id,
                        allocated_amount,
                        allocation_rule,
                        source_event_id,
                        created_at)
                    values (
                        @allocation_id,
                        @loan_id,
                        @cash_transaction_id,
                        @allocation_seq_no,
                        @target_type,
                        @target_id,
                        @allocated_amount,
                        @allocation_rule,
                        @source_event_id,
                        now());
                    """;
                insert.Parameters.AddWithValue("allocation_id", Guid.NewGuid());
                insert.Parameters.AddWithValue("loan_id", loanId);
                insert.Parameters.AddWithValue("cash_transaction_id", row.CashTransactionId);
                insert.Parameters.AddWithValue("allocation_seq_no", row.AllocationSequenceNumber);
                insert.Parameters.AddWithValue("target_type", row.TargetType);
                insert.Parameters.AddWithValue("target_id", row.TargetId);
                insert.Parameters.AddWithValue("allocated_amount", row.AllocatedAmount);
                insert.Parameters.AddWithValue("allocation_rule", row.AllocationRule);
                insert.Parameters.AddWithValue("source_event_id", sourceEventId);
                await insert.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }
        }

        if (batch.FeeBalances is not null)
        {
            foreach (var row in batch.FeeBalances)
            {
                await using var insert = connection.CreateCommand();
                insert.Transaction = transaction;
                insert.CommandText =
                    $"""
                    insert into {Qualified("fee_balance")} (
                        fee_balance_id,
                        loan_id,
                        fee_type,
                        effective_date,
                        original_amount,
                        unpaid_amount,
                        source_event_id,
                        note,
                        created_at)
                    values (
                        @fee_balance_id,
                        @loan_id,
                        @fee_type,
                        @effective_date,
                        @original_amount,
                        @unpaid_amount,
                        @source_event_id,
                        @note,
                        now());
                    """;
                insert.Parameters.AddWithValue("fee_balance_id", row.FeeBalanceId);
                insert.Parameters.AddWithValue("loan_id", loanId);
                insert.Parameters.AddWithValue("fee_type", row.FeeType);
                insert.Parameters.AddWithValue("effective_date", row.EffectiveDate);
                insert.Parameters.AddWithValue("original_amount", row.OriginalAmount);
                insert.Parameters.AddWithValue("unpaid_amount", row.UnpaidAmount);
                insert.Parameters.AddWithValue("source_event_id", sourceEventId);
                insert.Parameters.AddWithValue("note", (object?)row.Note ?? DBNull.Value);
                await insert.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }
        }

        if (batch.OutboxMessages is not null)
        {
            foreach (var row in batch.OutboxMessages)
            {
                await using var insert = connection.CreateCommand();
                insert.Transaction = transaction;
                // Projection and reconciliation requests share one key per loan. If the pending one carries
                // no tenant, a strict host never claims it, so this command, which asks for the same work,
                // gives it the tenant it was committed under. Its payload and dates stay as recorded.
                insert.CommandText =
                    $"""
                    insert into {Qualified("outbox_message")} as existing (
                        outbox_message_id,
                        topic,
                        message_key,
                        payload,
                        headers,
                        occurred_at,
                        visible_after,
                        processed_at,
                        error_count,
                        last_error)
                    values (
                        @outbox_message_id,
                        @topic,
                        @message_key,
                        cast(@payload as jsonb),
                        cast(@headers as jsonb),
                        @occurred_at,
                        @visible_after,
                        null,
                        0,
                        null)
                    on conflict (topic, message_key) do update
                        set headers = (case when jsonb_typeof(existing.headers) = 'object' then existing.headers else jsonb_build_object() end)
                            || jsonb_build_object('tenantId', excluded.headers -> 'tenantId')
                        where existing.processed_at is null
                          and existing.headers ->> 'tenantId' is null
                          and excluded.headers ->> 'tenantId' is not null;
                    """;
                insert.Parameters.AddWithValue("outbox_message_id", Guid.NewGuid());
                insert.Parameters.AddWithValue("topic", row.Topic);
                insert.Parameters.AddWithValue("message_key", row.MessageKey);
                insert.Parameters.AddWithValue("payload", row.PayloadJson);
                insert.Parameters.AddWithValue("headers", RetainTenant(row.HeadersJson));
                insert.Parameters.AddWithValue("occurred_at", row.OccurredAt.UtcDateTime);
                insert.Parameters.AddWithValue("visible_after", (row.VisibleAfter ?? row.OccurredAt).UtcDateTime);
                if (await insert.ExecuteNonQueryAsync(ct).ConfigureAwait(false) != 1 && requireNewArtifacts)
                    throw RemittanceConflict();
            }
        }
    }

    private async Task<IReadOnlyDictionary<Guid, IReadOnlyList<LoanTermsVersionDto>>> LoadTermsVersionProjectionsCoreAsync(
        NpgsqlConnection connection,
        IReadOnlyCollection<Guid> loanIds,
        CancellationToken ct)
    {
        await using var command = connection.CreateCommand();
        command.CommandText =
            $"""
            select terms_version,
                   terms_hash,
                   source_action,
                   amendment_reason,
                   recorded_at,
                   origination_date,
                   maturity_date,
                   commitment_amount,
                   base_currency,
                   rate_type_kind,
                   fixed_annual_rate,
                   interest_index_name,
                   spread_bps,
                   floor_rate,
                   cap_rate,
                   day_count_basis,
                   payment_frequency,
                   amortization_type,
                   commitment_fee_rate,
                   default_rate_spread_bps,
                   prepayment_allowed,
                   covenants_json::text,
                   interest_only_months,
                   grace_period_days,
                   effective_rate_floor,
                   effective_rate_cap,
                   prepayment_penalty_rate,
                   pik_capitalization_json::text,
                   rate_reset_schedule_json::text,
                   loan_id, projection_version, accrual_formula_version
            from {Qualified("loan_terms_version")}
            where loan_id = any(@loan_ids)
            order by terms_version desc;
            """;
        return await ReadByKeyAsync(command, "loan_ids", loanIds, 29,
            static reader =>
            {
                var terms = new DirectLendingTermsDto(
                    DateOnly.FromDateTime(reader.GetDateTime(5)),
                    DateOnly.FromDateTime(reader.GetDateTime(6)),
                    reader.GetDecimal(7),
                    ParseEnum<CurrencyCode>(reader.GetString(8)),
                    ParseEnum<RateTypeKind>(reader.GetString(9)),
                    reader.IsDBNull(10) ? null : reader.GetDecimal(10),
                    reader.IsDBNull(11) ? null : reader.GetString(11),
                    reader.IsDBNull(12) ? null : reader.GetDecimal(12),
                    reader.IsDBNull(13) ? null : reader.GetDecimal(13),
                    reader.IsDBNull(14) ? null : reader.GetDecimal(14),
                    ParseEnum<DayCountBasis>(reader.GetString(15)),
                    ParseEnum<PaymentFrequency>(reader.GetString(16)),
                    ParseEnum<AmortizationType>(reader.GetString(17)),
                    reader.IsDBNull(18) ? null : reader.GetDecimal(18),
                    reader.IsDBNull(19) ? null : reader.GetDecimal(19),
                    reader.GetBoolean(20),
                    NormalizeJsonText(reader.IsDBNull(21) ? null : reader.GetString(21)),
                    reader.GetInt32(22),
                    reader.IsDBNull(23) ? null : reader.GetInt32(23),
                    reader.IsDBNull(24) ? null : reader.GetDecimal(24),
                    reader.IsDBNull(25) ? null : reader.GetDecimal(25),
                    reader.IsDBNull(26) ? null : reader.GetDecimal(26))
                {
                    PikCapitalization = ParseNullableJson<PikCapitalizationPolicy>(reader.IsDBNull(27) ? null : reader.GetString(27)),
                    RateResetSchedule = ParseNullableJson<FloatingRateResetSchedule>(reader.IsDBNull(28) ? null : reader.GetString(28)),
                    ProjectionVersion = reader.IsDBNull(30) ? null : reader.GetInt32(30),
                    AccrualFormulaVersion = reader.IsDBNull(31) ? null : reader.GetInt32(31)
                };

                return new LoanTermsVersionDto(
                    reader.GetInt32(0),
                    reader.GetString(1),
                    terms,
                    reader.GetString(2),
                    reader.IsDBNull(3) ? null : reader.GetString(3),
                    new DateTimeOffset(reader.GetDateTime(4), TimeSpan.Zero));
            }, ct).ConfigureAwait(false);
    }

    private async Task<IReadOnlyDictionary<Guid, IReadOnlyList<DrawdownLotDto>>> LoadDrawdownLotsCoreAsync(
        NpgsqlConnection connection,
        IReadOnlyCollection<Guid> loanIds,
        CancellationToken ct)
    {
        await using var command = connection.CreateCommand();
        command.CommandText =
            $"""
            select lot_id,
                   drawdown_date,
                   settle_date,
                   original_principal,
                   remaining_principal,
                   external_ref,
                   loan_id
            from {Qualified("drawdown_lot_projection")}
            where loan_id = any(@loan_ids)
            order by drawdown_date, lot_id;
            """;
        return await ReadByKeyAsync(command, "loan_ids", loanIds, 6,
            static reader => new DrawdownLotDto(
                reader.GetGuid(0),
                DateOnly.FromDateTime(reader.GetDateTime(1)),
                DateOnly.FromDateTime(reader.GetDateTime(2)),
                reader.GetDecimal(3),
                reader.GetDecimal(4),
                reader.IsDBNull(5) ? null : reader.GetString(5)), ct).ConfigureAwait(false);
    }

    private async Task<IReadOnlyDictionary<Guid, IReadOnlyList<ServicingRevisionDto>>> LoadServicingRevisionsCoreAsync(
        NpgsqlConnection connection,
        IReadOnlyCollection<Guid> loanIds,
        CancellationToken ct)
    {
        await using var command = connection.CreateCommand();
        command.CommandText =
            $"""
            select revision_number,
                   revision_source_type,
                   effective_as_of_date,
                   created_at,
                   notes,
                   loan_id
            from {Qualified("servicing_revision_projection")}
            where loan_id = any(@loan_ids)
            order by revision_number desc;
            """;
        return await ReadByKeyAsync(command, "loan_ids", loanIds, 5,
            static reader => new ServicingRevisionDto(
                reader.GetInt64(0),
                reader.GetString(1),
                DateOnly.FromDateTime(reader.GetDateTime(2)),
                new DateTimeOffset(reader.GetDateTime(3), TimeSpan.Zero),
                reader.GetString(4)), ct).ConfigureAwait(false);
    }

    private async Task<IReadOnlyDictionary<Guid, IReadOnlyList<DailyAccrualEntryDto>>> LoadAccrualEntriesCoreAsync(
        NpgsqlConnection connection,
        IReadOnlyCollection<Guid> loanIds,
        CancellationToken ct)
    {
        await using var command = connection.CreateCommand();
        command.CommandText =
            $"""
            select accrual_entry_id,
                   accrual_date,
                   interest_amount,
                   commitment_fee_amount,
                   penalty_amount,
                   annual_rate_applied,
                   recorded_at,
                   pik_interest_amount,
                   pik_capitalization_deferred,
                   loan_id, period_totals
            from {Qualified("accrual_entry_projection")}
            where loan_id = any(@loan_ids)
            order by accrual_date desc, accrual_entry_id;
            """;
        return await ReadByKeyAsync(command, "loan_ids", loanIds, 9,
            static reader => new DailyAccrualEntryDto(
                reader.GetGuid(0),
                DateOnly.FromDateTime(reader.GetDateTime(1)),
                reader.GetDecimal(2),
                reader.GetDecimal(3),
                reader.GetDecimal(4),
                reader.GetDecimal(5),
                new DateTimeOffset(reader.GetDateTime(6), TimeSpan.Zero),
                reader.GetDecimal(7),
                reader.GetBoolean(8))
            {
                PeriodTotals = reader.IsDBNull(10) ? null : JsonSerializer.Deserialize<AccrualPeriodTotals>(reader.GetString(10), JsonOptions)
                    ?? throw new InvalidDataException("Missing contractual accrual totals.")
            }, ct).ConfigureAwait(false);
    }

    private async Task<long> LoadCurrentVersionAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        Guid loanId,
        CancellationToken ct)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText =
            $"""
            select coalesce((
                select aggregate_version
                from {Qualified("loan_state")}
                where loan_id = @loan_id
                for update), 0);
            """;
        command.Parameters.AddWithValue("loan_id", loanId);
        return (long)(await command.ExecuteScalarAsync(ct).ConfigureAwait(false) ?? 0L);
    }

    private async Task<NpgsqlConnection> OpenConnectionAsync(CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(_options.ConnectionString))
        {
            throw new InvalidOperationException("DirectLendingOptions.ConnectionString is not configured.");
        }

        var connection = new NpgsqlConnection(_options.ConnectionString);
        await connection.OpenAsync(ct).ConfigureAwait(false);
        return connection;
    }

    /// <summary>
    /// Runs a query filtered by a set of ids and returns its rows by id, in query order. Every
    /// requested id has an entry, so an id without rows reads as an empty list.
    /// </summary>
    private static async Task<IReadOnlyDictionary<Guid, IReadOnlyList<T>>> ReadByKeyAsync<T>(
        NpgsqlCommand command,
        string parameterName,
        IReadOnlyCollection<Guid> keys,
        int keyOrdinal,
        Func<NpgsqlDataReader, T> readRow,
        CancellationToken ct)
    {
        command.Parameters.AddWithValue(parameterName, keys.ToArray());
        var rows = keys.Distinct().ToDictionary(static key => key, static _ => new List<T>());
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            rows[reader.GetGuid(keyOrdinal)].Add(readRow(reader));
        }

        return rows.ToDictionary(static pair => pair.Key, static pair => (IReadOnlyList<T>)pair.Value);
    }

    private string Qualified(string table) => $"{_options.Schema}.{table}";

    private bool ShouldCreateSnapshot(long aggregateVersion)
        => aggregateVersion == 1
            || (_options.SnapshotIntervalVersions > 0 && aggregateVersion % _options.SnapshotIntervalVersions == 0);

    private static TEnum ParseEnum<TEnum>(string value)
        where TEnum : struct, Enum
        => Enum.Parse<TEnum>(value, ignoreCase: true);

    private static string? NormalizeJsonText(string? value)
        => string.Equals(value, "null", StringComparison.OrdinalIgnoreCase) ? null : value;

    private static T? ParseNullableJson<T>(string? json)
    {
        var normalized = NormalizeJsonText(json);
        return normalized is null
            ? default
            : JsonSerializer.Deserialize<T>(normalized, JsonOptions);
    }
}

using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Meridian.Contracts.DirectLending;
using Meridian.Contracts.Integrity;
using Meridian.Storage.DirectLending;

namespace Meridian.Application.DirectLending;

/// <summary>
/// Strict, versioned statement history. A v1 object is readable but may only be rewritten by an
/// explicit migration. The tagged array prevents a v1 binary from discarding identity data on save.
/// </summary>
internal static class ServicerStatementHistory
{
    private const string Tag = "meridian.servicer-state";
    private const int Schema = 2;
    private static readonly JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Converters = { new JsonStringEnumConverter(allowIntegerValues: false) },
        AllowDuplicateProperties = false,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        RespectNullableAnnotations = true,
        RespectRequiredConstructorParameters = true
    };

    public static string Encode(ServicerStatementState state)
    {
        if (state.IsLegacy || state.Version <= 0)
            throw new InvalidOperationException("Only versioned statement history can be written.");
        Validate(state);
        // Use the exact JSON payload for integrity. Do not reserialize dates, amounts or property
        // order before validation. The PostgreSQL snapshot uses json rather than jsonb.
        var payload = JsonSerializer.Serialize(state, Options);
        return $"[\"{Tag}\",{Schema},{payload},\"{Sha256Digest.ComputeUtf8(payload)}\"]";
    }

    public static ServicerStatementState Decode(ReadOnlyMemory<byte> bytes, RemittanceSnapshot? database = null)
    {
        if (bytes.Span.StartsWith(Encoding.UTF8.Preamble))
            bytes = bytes[Encoding.UTF8.Preamble.Length..];
        using var document = JsonDocument.Parse(bytes, new JsonDocumentOptions { AllowDuplicateProperties = false });
        var root = document.RootElement;
        bool legacy = root.ValueKind == JsonValueKind.Object;
        if (legacy)
        {
            if (database is not null || root.EnumerateObject().Any(p => p.Name is not ("batches" or "loanNumbers")))
                throw new JsonException("Unknown statement history object. Only the v1 file format can be upgraded.");
        }
        else
        {
            if (root.ValueKind != JsonValueKind.Array || root.GetArrayLength() != 4 ||
                root[0].ValueKind != JsonValueKind.String || !root[0].ValueEquals(Tag) ||
                root[1].ValueKind != JsonValueKind.Number || !root[1].TryGetInt32(out int schema) || schema != Schema ||
                root[2].ValueKind != JsonValueKind.Object || root[3].ValueKind != JsonValueKind.String ||
                !root[3].ValueEquals(Sha256Digest.ComputeUtf8(root[2].GetRawText())))
                throw new JsonException("Unrecognized or damaged servicer statement history. Reconcile the retained history before use.");
        }

        var payload = legacy ? root : root[2];
        var state = payload.Deserialize<ServicerStatementState>(Options)
            ?? throw new JsonException("Missing statement history.");
        if (!legacy)
        {
            // Initializers on newly introduced collections must never turn absent history into [].
            foreach (var property in Options.GetTypeInfo(typeof(ServicerStatementState)).Properties)
            {
                if (property.Get is not null && property.Set is not null && !payload.TryGetProperty(property.Name, out _))
                    throw new JsonException($"Missing required servicer history member '{property.Name}'.");
            }
            if (state.Version <= 0 || database is not null && state.Version > database.Version)
                throw new JsonException("Inconsistent servicer history version.");
        }

        state = state with
        {
            IsLegacy = legacy,
            Version = database?.Version ?? state.Version,
            Receipts = database?.Receipts ?? []
        };
        Validate(state);
        return state;
    }

    public static ServicerStatementState Advance(ServicerStatementState current, ServicerStatementState next)
    {
        if (current.IsLegacy || next.IsLegacy)
            throw new InvalidOperationException("Stop all writers and explicitly migrate the v1 servicer history first.");
        if (current.MigratedFromSha256 != next.MigratedFromSha256 ||
            current.DatabaseCutoverSha256 != next.DatabaseCutoverSha256)
            throw new InvalidOperationException("A statement transition cannot change migration evidence.");

        var state = next with { Version = checked(current.Version + 1), Receipts = current.Receipts };
        Validate(state);

        // A correction appends a revision. Removing a mapping or resolving an attempt may change
        // status and issues, but can never replace an old batch or discard its successful outcomes.
        if (current.Aliases.Except(state.Aliases).Any() || current.Revocations.Except(state.Revocations).Any() ||
            current.LoanNumbers.Except(state.LoanNumbers).Except(state.Revocations).Any())
            throw new InvalidOperationException("A transition cannot discard an alias or mapping history.");

        var reviews = state.Reviews.ToDictionary(c => c.Review.ReviewId);
        foreach (var old in current.Reviews)
        {
            if (!reviews.TryGetValue(old.Review.ReviewId, out var entry) || old.Scope != entry.Scope ||
                old.Digest != entry.Digest || old.SubmittedAt != entry.SubmittedAt ||
                old.Review.Decision is not null && JsonSerializer.Serialize(old, Options) != JsonSerializer.Serialize(entry, Options))
                throw new InvalidOperationException("A transition cannot discard a proposal or rewrite a review decision.");
        }

        var batches = state.Batches.ToDictionary(r => r.Batch.BatchId!.Value);
        foreach (var reservation in current.Reservations.Except(state.Reservations))
        {
            if (!batches.TryGetValue(reservation.BatchId, out var completed) ||
                completed.ImportOperationId != reservation.OperationId || completed.Scope != reservation.Scope ||
                completed.SubmissionHash != reservation.Digest)
                throw new InvalidOperationException("An unconfirmed report reservation cannot be released.");
        }

        foreach (var old in current.Batches)
        {
            if (!batches.TryGetValue(old.Batch.BatchId!.Value, out var retained) ||
                retained.Scope != old.Scope || retained.SubmittedText != old.SubmittedText ||
                retained.ImportOperationId != old.ImportOperationId || retained.SubmissionHash != old.SubmissionHash ||
                retained.Batch.RawPayloadHash != old.Batch.RawPayloadHash || retained.Batch.Kind != old.Batch.Kind ||
                retained.Batch.StatementDate != old.Batch.StatementDate || retained.Batch.ServicerName != old.Batch.ServicerName ||
                retained.Batch.Rows.Count != old.Batch.Rows.Count || retained.Facilities.Count != old.Facilities.Count ||
                old.Facilities.Any(pair => retained.Facilities.GetValueOrDefault(pair.Key) != pair.Value) ||
                retained.ApplyAttempts.Count < old.ApplyAttempts.Count)
                throw new InvalidOperationException("Statement batch or apply history would be lost.");
            foreach (var previous in old.ApplyAttempts)
            {
                if (!retained.ApplyAttempts.Any(a => a.RowId == previous.RowId && a.Mode == previous.Mode &&
                    a.StartedAtUtc == previous.StartedAtUtc && a.Claim == previous.Claim && a.PenaltyBasis == previous.PenaltyBasis &&
                    a.CallerCommandId == previous.CallerCommandId && (previous.Applied is null || a == previous)))
                    throw new InvalidOperationException("A transition cannot replace an attempt or rewrite a known outcome.");
            }
            for (var i = 0; i < old.Batch.Rows.Count; i++)
            {
                var prior = old.Batch.Rows[i];
                var row = retained.Batch.Rows[i];
                if ((row with { Status = prior.Status, Identity = prior.Identity, Issues = prior.Issues }) != prior ||
                    row.Identity?.OwnerId != prior.Identity?.OwnerId || row.Identity?.Revision != prior.Identity?.Revision ||
                    row.Identity?.EventKey != prior.Identity?.EventKey ||
                    prior.Status == ServicerStatementRowStatus.Applied && row.Status != prior.Status)
                    throw new InvalidOperationException("Retained statement identity and applied attribution are immutable.");
            }
        }
        return state;
    }

    private static void Validate(ServicerStatementState state)
    {
        if (state.Batches is null || state.LoanNumbers is null ||
            state.MigratedFromSha256 is { } original && !Sha256Digest.IsCanonical(original) ||
            state.DatabaseCutoverSha256 is { } cutover && !Sha256Digest.IsCanonical(cutover))
            throw new JsonException("Incomplete servicer state or invalid migration digest.");

        var ids = new HashSet<Guid>();
        var operations = new HashSet<(ServicerRemittanceScope?, Guid)>();
        var rows = new Dictionary<(Guid, string), ServicerStatementRowDto>();
        foreach (var record in state.Batches)
        {
            if (record?.Batch is not { BatchId: Guid id } batch || id == Guid.Empty || !ids.Add(id) ||
                record.ApplyAttempts is null || record.Facilities is null || batch.Rows is not { Count: > 0 } ||
                batch.RowCount != batch.Rows.Count || batch.Issues is null || batch.SuggestedActions is null ||
                !Sha256Digest.IsCanonical(batch.RawPayloadHash) || !Enum.IsDefined(batch.Kind))
                throw new JsonException("Invalid or duplicate servicer statement batch.");
            if (record.ImportOperationId is Guid operation)
            {
                if (state.IsLegacy || operation == Guid.Empty || !operations.Add((record.Scope, operation)) ||
                    !Sha256Digest.IsCanonical(record.SubmissionHash) || record.SubmittedText is null ||
                    record.Scope?.BindingId != batch.SourceBindingId || record.Scope?.SourceAccountId != batch.SourceAccountId)
                    throw new JsonException("Invalid or duplicate statement operation.");
            }
            else if (record.Scope is not null || record.Facilities.Count != 0 || record.SubmissionHash is not null ||
                record.SubmittedText is not null || batch.Rows.Any(r => r?.Identity is not null))
                throw new JsonException("A statement with source evidence must retain its admission operation.");
            foreach (var row in batch.Rows)
            {
                if (row is null || string.IsNullOrWhiteSpace(row.RowId) || !rows.TryAdd((id, row.RowId), row) ||
                    row.LoanId is not Guid loanId || loanId == Guid.Empty ||
                    !Sha256Digest.IsCanonical(row.RowHash) || !Enum.IsDefined(row.Kind) || !Enum.IsDefined(row.Status) ||
                    row.SuggestedApplyMode is { } mode && !Enum.IsDefined(mode))
                    throw new JsonException("Invalid or duplicate servicer statement row.");
            }
            var open = new HashSet<string>(StringComparer.Ordinal);
            var applied = new HashSet<string>(StringComparer.Ordinal);
            foreach (var attempt in record.ApplyAttempts)
            {
                if (attempt is null || !rows.TryGetValue((id, attempt.RowId), out var row) ||
                    attempt.StartedAtUtc == default || !Enum.IsDefined(attempt.Mode) ||
                    attempt.Applied.HasValue != attempt.CompletedAtUtc.HasValue ||
                    attempt.Applied is null && (!open.Add(row.RowId) || row.Status == ServicerStatementRowStatus.Applied) ||
                    attempt.Applied is true && (!applied.Add(row.RowId) || row.Status != ServicerStatementRowStatus.Applied))
                    throw new JsonException("Dangling or inconsistent servicer statement attempt.");
            }
            if (batch.Rows.Any(row => row.Status == ServicerStatementRowStatus.Applied && !applied.Contains(row.RowId)))
                throw new JsonException("An applied statement row is missing its positive outcome.");
        }

        if (state.Aliases is null || state.Reviews is null || state.Reservations is null || state.Revocations is null ||
            state.Aliases.Any(a => a is null) || state.Reviews.Any(c => c?.Review is null || c.Review.ReviewId == Guid.Empty) ||
            state.Reservations.Any(r => r is null || r.BatchId == Guid.Empty || r.OperationId == Guid.Empty ||
                ids.Contains(r.BatchId) || !Sha256Digest.IsCanonical(r.Digest)))
            throw new JsonException("Missing alias, review or reservation evidence.");
        var batches = state.Batches.ToDictionary(b => b.Batch.BatchId!.Value);
        foreach (var number in state.LoanNumbers.Concat(state.Revocations))
        {
            if (number is null || string.IsNullOrWhiteSpace(number.ServicerLoanNumber) ||
                !rows.TryGetValue((number.EstablishedByBatchId, number.EstablishedByRowId), out var row) ||
                number.LoanId == Guid.Empty || number.LoanId != row.LoanId ||
                number.Scope != batches[number.EstablishedByBatchId].Scope ||
                !string.Equals(number.ServicerLoanNumber.Trim(), row.ServicerLoanNumber?.Trim(), StringComparison.OrdinalIgnoreCase))
                throw new JsonException("A learned servicer number has no matching retained row.");
        }
        state.ValidateRemittances();
    }
}

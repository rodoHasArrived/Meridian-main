using System.Runtime.CompilerServices;
using System.Text.Json;
using Meridian.Contracts.Integrity;
using Meridian.Contracts.Ledger;
using Meridian.FinancialOperations.AccountingClassification;
using Meridian.Storage.Ledger;
using static Meridian.Contracts.Text.TextPrimitives;

namespace Meridian.Ui.Shared.Services;

public sealed partial class ManualJournalEntryWorkbenchService
{
    private static readonly ConditionalWeakTable<IManualJournalEntryDraftStore, InMemoryManualJournalMutationRecoveryStore>
        EphemeralRecoveryStores = new();
    private readonly IManualJournalMutationRecoveryStore _mutationRecovery;
    // Only accessed while holding the recovery store's full-command lease.
    private MutationCommand? _mutationCommand;
    private IManualJournalMutationSession? _mutationSession;

    internal static IManualJournalMutationRecoveryStore DefaultMutationRecoveryFor(IManualJournalEntryDraftStore store)
        => store switch
        {
            FileManualJournalEntryDraftStore fileStore => new FileManualJournalMutationRecoveryStore(fileStore.MutationRecoveryDirectory),
            PostgresManualJournalEntryDraftStore postgresStore => new PostgresManualJournalMutationRecoveryStore(postgresStore.Options),
            _ => EphemeralRecoveryStores.GetValue(store, static _ => new InMemoryManualJournalMutationRecoveryStore())
        };

    private sealed record MutationCommand(string Key, string RequestHash, string ScopeKey, Guid JournalEntryId, bool OperationIsLifecycle);

    // The final ledger mutation shares the same lease as draft saves, lifecycle changes
    // and crash recovery. Do not run a lifecycle command while this lease is held.
    internal async Task<IAsyncDisposable> FreezeForPeriodCloseAsync(LedgerPeriodDto period, string fund,
        string? tenant, string? company, CancellationToken ct)
    {
        var session = await _mutationRecovery.OpenSessionAsync(ct).ConfigureAwait(false);
        try
        {
            var scope = RecoveryScope(fund, tenant, company);
            var pending = await session.ListPendingAsync(ct).ConfigureAwait(false);
            if (pending.Any(intent => intent.ScopeKey == scope &&
                (intent.After.Any(d => LedgerPeriodCloseControl.BelongsToPeriod(d, period))
                 || intent.Before.Any(d => d is not null && LedgerPeriodCloseControl.BelongsToPeriod(d, period)))))
                throw new InvalidOperationException("Recover pending journal work for this period before ledger lock.");
            return session;
        }
        catch
        {
            await session.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    private static string RecoveryScope(string fund, string? tenant, string? company)
        => JsonSerializer.Serialize(new[]
        {
            NormalizeFundProfileId(fund).ToUpperInvariant(),
            NormalizeOptional(tenant)?.ToUpperInvariant(),
            NormalizeOptional(company)?.ToUpperInvariant()
        }, ManualJournalMutationJsonContext.Default.StringArray);

    private async Task<T> ExecuteMutationAsync<TRequest, T>(
        string operation, TRequest request, string fund, Guid journalEntryId, int version,
        string? tenant, string? company, string? correlationId, Func<string?, string?, Task<T>> execute,
        CancellationToken ct, bool replayThroughValidation = false, string? fingerprintSalt = null,
        Func<string?, string?, IReadOnlyList<ManualJournalMutationIntent>, Task>? validateBeforeRecovery = null) where T : class
    {
        ArgumentNullException.ThrowIfNull(request);
        var scope = RecoveryScope(fund, tenant, company);
        var requestHash = FingerprintRequest(JsonSerializer.SerializeToElement(request,
            typeof(TRequest), ManualJournalMutationJsonContext.Default), fingerprintSalt);
        // Correlation IDs identify one client attempt, but legacy workstation clients reuse a
        // stable value across edits. Bind every receipt to the optimistic version and canonical
        // request as well, so a later edit cannot collide with an earlier completed command while
        // an exact retry still resolves the same receipt.
        var identity = NormalizeOptional(correlationId)?.ToUpperInvariant() ?? "NO-CORRELATION";
        identity = $"{identity}|version:{version}|request:{requestHash}";
        var key = Sha256Digest.ComputeUtf8($"{scope}|{journalEntryId:D}|{operation}|{identity}");
        await using var session = await _mutationRecovery.OpenSessionAsync(ct).ConfigureAwait(false);
        var pendingIntents = await session.ListPendingAsync(ct).ConfigureAwait(false);
        var resolved = await ResolveMutationScopeAsync(fund, journalEntryId, tenant, company, pendingIntents, ct).ConfigureAwait(false);
        if (validateBeforeRecovery is not null)
            await validateBeforeRecovery(resolved.Tenant, resolved.Company, pendingIntents).ConfigureAwait(false);
        var resolvedScope = RecoveryScope(fund, resolved.Tenant, resolved.Company);
        var command = new MutationCommand(key, requestHash, scope, journalEntryId, operation.StartsWith("lifecycle-", StringComparison.Ordinal));

        // Keep the original key algorithm, but also look up the same request with only its
        // top-level scope omitted/supplied. These bounded aliases work for legacy archives too.
        ManualJournalMutationIntent? retained = null;
        foreach (var candidate in ScopeCompatibleCommands(request, command, operation, fund, version,
                     correlationId, resolved.Tenant, resolved.Company, fingerprintSalt))
        {
            var receipt = await session.GetAsync(candidate.Key, ct).ConfigureAwait(false);
            if (receipt is null || !PendingMatchesScope(receipt, resolvedScope, journalEntryId))
                continue;
            if (!string.Equals(receipt.RequestHash, candidate.RequestHash, StringComparison.Ordinal))
                throw new InvalidOperationException("The manual journal command identity was reused with different input or actor.");
            if (retained is not null && retained.CommandKey != receipt.CommandKey)
                throw new InvalidOperationException("Multiple retained manual journal commands match this retry; preserve their receipts for investigation.");
            retained = receipt;
            command = candidate;
        }
        key = command.Key;
        await ValidateConsolidationMutationAsync(operation, fund, journalEntryId,
            resolved.Tenant, resolved.Company, pendingIntents, retained, ct).ConfigureAwait(false);
        await ValidateAgreementMutationAsync(operation, fund, journalEntryId,
            resolved.Tenant, resolved.Company, pendingIntents, retained, ct).ConfigureAwait(false);

        foreach (var pending in pendingIntents)
        {
            if (!PendingMatchesScope(pending, resolvedScope, journalEntryId))
                continue;
            var applied = await RecoverMutationAsync(pending, session, ct).ConfigureAwait(false);
            if (!applied)
            {
                if (pending.CommandKey != key)
                    throw new InvalidOperationException("An earlier manual journal command requires its original retry before another mutation.");
                // The before-images and absence of any committed journal were verified. Discard
                // only this unapplied plan, then run ALL current authority and version checks.
                await session.DiscardUnappliedAsync(pending, ct).ConfigureAwait(false);
                retained = null;
            }
            else if (pending.CommandKey == key)
                retained = pending with { Completed = true };
        }

        if (retained is not null)
        {
            await VerifyCommittedPostingAsync(retained, requirePresent: true, ct).ConfigureAwait(false);
            foreach (var expected in retained.After)
            {
                var current = await _draftStore.GetAsync(expected.FundProfileId, expected.JournalEntryId, ct,
                    expected.TenantId, expected.CompanyId).ConfigureAwait(false);
                if (current is null || current.Version < expected.Version || current.LedgerBookId != expected.LedgerBookId ||
                    (current.Version == expected.Version && !DraftMatches(current, expected)))
                    throw new InvalidOperationException("The completed manual journal receipt conflicts with retained draft state.");
            }
            foreach (var audit in retained.AuditEvents)
                await _auditStore.AppendAsync(audit, ct).ConfigureAwait(false);
            if (!replayThroughValidation)
                return retained.Result.Deserialize<T>(ManualJournalMutationJsonContext.Default.Options)
                    ?? throw new InvalidOperationException("Manual journal command receipt has no result.");
        }

        _mutationCommand = command;
        _mutationSession = session;
        try
        {
            var result = await execute(resolved.Tenant, resolved.Company).ConfigureAwait(false);
            var unresolved = await session.GetAsync(key, ct).ConfigureAwait(false);
            if (unresolved is { Completed: false })
                throw new InvalidOperationException("Manual journal mutation audit recovery remains unresolved.");
            return result;
        }
        finally
        {
            _mutationCommand = null;
            _mutationSession = null;
        }
    }

    private static IEnumerable<MutationCommand> ScopeCompatibleCommands<TRequest>(TRequest request,
        MutationCommand original, string operation, string fund, int version, string? correlationId,
        string? tenant, string? company, string? salt)
    {
        yield return original;
        var seen = new HashSet<string>(StringComparer.Ordinal) { original.Key };
        foreach (var candidateTenant in new[] { tenant, null }.Distinct())
            foreach (var candidateCompany in new[] { company, null }.Distinct())
            {
                var json = JsonSerializer.SerializeToNode(request, typeof(TRequest), ManualJournalMutationJsonContext.Default)!;
                json["TenantId"] = candidateTenant;
                json["CompanyId"] = candidateCompany;
                var candidateScope = RecoveryScope(fund,
                    candidateTenant ?? json["Draft"]?["TenantId"]?.GetValue<string>(),
                    candidateCompany ?? json["Draft"]?["CompanyId"]?.GetValue<string>());
                using var document = JsonDocument.Parse(json.ToJsonString());
                var hash = FingerprintRequest(document.RootElement, salt);
                var correlation = NormalizeOptional(correlationId)?.ToUpperInvariant() ?? "NO-CORRELATION";
                var key = Sha256Digest.ComputeUtf8($"{candidateScope}|{original.JournalEntryId:D}|{operation}|{correlation}|version:{version}|request:{hash}");
                if (seen.Add(key))
                    yield return original with { Key = key, RequestHash = hash, ScopeKey = candidateScope };
            }
    }

    internal async Task RecoverPendingJournalAsync(string fund, Guid journalEntryId,
        string? tenant, string? company, CancellationToken ct)
    {
        await using var session = await _mutationRecovery.OpenSessionAsync(ct).ConfigureAwait(false);
        var pending = await session.ListPendingAsync(ct).ConfigureAwait(false);
        var resolved = await ResolveMutationScopeAsync(fund, journalEntryId, tenant, company, pending, ct).ConfigureAwait(false);
        await ValidateConsolidationMutationAsync("recover", fund, journalEntryId,
            resolved.Tenant, resolved.Company, pending, null, ct).ConfigureAwait(false);
        await ValidateAgreementMutationAsync("recover", fund, journalEntryId,
            resolved.Tenant, resolved.Company, pending, null, ct).ConfigureAwait(false);
        foreach (var intent in pending.Where(intent => PendingMatchesScope(intent,
                     RecoveryScope(fund, resolved.Tenant, resolved.Company), journalEntryId)))
            if (!await RecoverMutationAsync(intent, session, ct).ConfigureAwait(false))
                throw new InvalidOperationException("An earlier manual journal command requires its original retry before duplicate intake can succeed.");
    }

    private static void EnsureConsistentMutationScope(string? requested, string? draft, string field)
    {
        if (NormalizeOptional(requested) is { } explicitScope && NormalizeOptional(draft) is { } draftScope &&
            !string.Equals(explicitScope, draftScope, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException($"The manual journal request and draft specify different {field} identities.");
    }

    private async Task<(string? Tenant, string? Company)> ResolveMutationScopeAsync(
        string fund, Guid journalEntryId, string? tenant, string? company,
        IReadOnlyList<ManualJournalMutationIntent> pending, CancellationToken ct)
    {
        var current = await _draftStore.ListAsync(NormalizeFundProfileId(fund), ct: ct, tenantId: NormalizeOptional(tenant), companyId: NormalizeOptional(company)).ConfigureAwait(false);
        var candidates = current.Concat(pending.SelectMany(intent => intent.After.Concat(intent.Before.OfType<ManualJournalEntryDraftDto>())))
            .Where(draft => draft.JournalEntryId == journalEntryId &&
                string.Equals(NormalizeFundProfileId(draft.FundProfileId), NormalizeFundProfileId(fund), StringComparison.OrdinalIgnoreCase) &&
                (NormalizeOptional(tenant) is null || string.Equals(NormalizeOptional(draft.TenantId), NormalizeOptional(tenant), StringComparison.OrdinalIgnoreCase)) &&
                (NormalizeOptional(company) is null || string.Equals(NormalizeOptional(draft.CompanyId), NormalizeOptional(company), StringComparison.OrdinalIgnoreCase)))
            .GroupBy(draft => RecoveryScope(draft.FundProfileId, draft.TenantId, draft.CompanyId), StringComparer.Ordinal)
            .Select(group => group.First())
            .Take(2)
            .ToArray();
        if (candidates.Length > 1)
            throw new InvalidOperationException("The manual journal scope is ambiguous; supply its tenant and company before retrying.");
        return candidates.Length == 0
            ? (NormalizeOptional(tenant), NormalizeOptional(company))
            : (NormalizeOptional(candidates[0].TenantId), NormalizeOptional(candidates[0].CompanyId));
    }

    private static bool PendingMatchesScope(ManualJournalMutationIntent pending, string requestedScope, Guid journalEntryId)
        => pending.After.Concat(pending.Before.OfType<ManualJournalEntryDraftDto>())
            .Any(draft => draft.JournalEntryId == journalEntryId && string.Equals(
                RecoveryScope(draft.FundProfileId, draft.TenantId, draft.CompanyId), requestedScope, StringComparison.Ordinal));

    private async Task PersistMutationAsync<T>(
        IReadOnlyList<ManualJournalEntryDraftDto> drafts, IReadOnlyList<string> actions,
        string actor, string? correlationId, IReadOnlyList<string>? principals, T result,
        CancellationToken ct, LedgerJournalEntryWrite? posting = null, string? assetPostPlanForCommandKey = null)
    {
        var command = _mutationCommand ?? throw new InvalidOperationException("Manual journal mutation requires a command lease.");
        var session = _mutationSession ?? throw new InvalidOperationException("Manual journal mutation requires a recovery session.");
        if (drafts.Count == 0 || drafts.Count != actions.Count)
            throw new InvalidOperationException("Manual journal mutation has incomplete audit actions.");
        var before = new List<ManualJournalEntryDraftDto?>();
        var audits = new List<AccountingActionAuditEventDto>();
        for (var index = 0; index < drafts.Count; index++)
        {
            var draft = drafts[index];
            var prior = await _draftStore.GetAsync(draft.FundProfileId, draft.JournalEntryId, ct,
                draft.TenantId, draft.CompanyId).ConfigureAwait(false);
            if (posting is not null)
            {
                if (ClassificationEvidence.IsProtected(draft) || ClassificationEvidence.IsProtected(prior))
                    await ValidateStatementAccountingAsync(draft, ct).ConfigureAwait(false);
                await ValidateCurrentConsolidationDraftAsync(prior ?? draft, ct).ConfigureAwait(false);
                await ValidateCurrentAgreementDraftAsync(prior ?? draft, ct).ConfigureAwait(false);
            }
            before.Add(prior);
            audits.Add(new AccountingActionAuditEventDto(
                CreateDeterministicGuid("manual-je-mutation-audit", command.Key, index.ToString(System.Globalization.CultureInfo.InvariantCulture)),
                draft.UpdatedAtUtc, RequireText(actor, nameof(actor)), actions[index], draft.FundProfileId,
                draft.LedgerBookId, NormalizeOptional(correlationId), prior is null ? Sha256Digest.ComputeUtf8("null") : Hash(prior), Hash(draft),
                draft.ValidationIssues, draft.EvidenceLinks, draft.CompanyId, NormalizePrincipalIds(principals), draft.TenantId));
        }
        var intent = new ManualJournalMutationIntent(command.Key, command.RequestHash, command.ScopeKey,
            command.JournalEntryId, before, drafts, audits, posting,
            JsonSerializer.SerializeToElement(result, result!.GetType(), ManualJournalMutationJsonContext.Default))
        { AssetPostPlanForCommandKey = assetPostPlanForCommandKey };
        await session.RetainAsync(intent, ct).ConfigureAwait(false);
        if (posting is not null)
        {
            if (_postingTarget is not null)
                await _postingTarget.PostAsync(posting, ct).ConfigureAwait(false);
            else
                await (_journalStore ?? throw new InvalidOperationException("The journal store is unavailable."))
                    .AppendAsync(posting, ct).ConfigureAwait(false);
            await VerifyCommittedPostingAsync(intent, requirePresent: true, ct).ConfigureAwait(false);
        }
        await _draftStore.SaveBatchAsync(drafts, ct).ConfigureAwait(false);
        await CompleteMutationAsync(intent, session, ct).ConfigureAwait(false);
    }

    /// <returns>False only when every original draft is unchanged and no journal was committed.</returns>
    private async Task<bool> RecoverMutationAsync(ManualJournalMutationIntent intent,
        IManualJournalMutationSession session, CancellationToken ct)
    {
        if (intent.After.Count == 0 || intent.Before.Count != intent.After.Count || intent.AuditEvents.Count != intent.After.Count)
            throw new InvalidOperationException("Manual journal recovery receipt is incomplete.");
        var allBefore = true;
        var allAfter = true;
        for (var index = 0; index < intent.After.Count; index++)
        {
            var expected = intent.After[index];
            var actual = await _draftStore.GetAsync(expected.FundProfileId, expected.JournalEntryId, ct,
                expected.TenantId, expected.CompanyId).ConfigureAwait(false);
            allBefore &= DraftMatches(actual, intent.Before[index]);
            allAfter &= DraftMatches(actual, expected);
        }
        if (intent.AssetPostPlanForCommandKey is not null)
        {
            if (intent.After.Count != 1 || intent.Before[0] is not { } prior ||
                prior.Status != ManualJournalEntryStatusDto.Approved || intent.After[0].Status != ManualJournalEntryStatusDto.Approved ||
                intent.After[0].AssetAccountingPostIntent?.OriginalCommandHash != intent.RequestHash ||
                intent.After[0].Version != prior.Version + 1 || (!allBefore && !allAfter))
                throw new InvalidOperationException("The retained canonical asset posting plan conflicts with draft authority.");
            EnsureAssetAccountingDraftMatchesSource(intent.After[0]);
            _ = ValidateAssetApprovalReceipt(intent.After[0]);
            if (allBefore)
                await _draftStore.SaveBatchAsync(intent.After, ct).ConfigureAwait(false);
            await CompleteMutationAsync(intent, session, ct).ConfigureAwait(false);
            return true;
        }
        var posted = await VerifyCommittedPostingAsync(intent, requirePresent: false, ct).ConfigureAwait(false);
        if (allBefore && !posted)
            return false;
        if (allBefore && posted)
        {
            // Financial facts already exist. Do not execute the posting target, reconsider the
            // approved command, or edit those facts; finish only the retained workbench outcome.
            await _draftStore.SaveBatchAsync(intent.After, ct).ConfigureAwait(false);
        }
        else if (!allAfter || (intent.Posting is not null && !posted))
            throw new InvalidOperationException("Manual journal recovery conflicts with retained draft or journal state.");
        await CompleteMutationAsync(intent, session, ct).ConfigureAwait(false);
        return true;
    }

    private async Task CompleteMutationAsync(ManualJournalMutationIntent intent,
        IManualJournalMutationSession session, CancellationToken ct)
    {
        foreach (var audit in intent.AuditEvents)
            await _auditStore.AppendAsync(audit, ct).ConfigureAwait(false);
        await session.CompleteAsync(intent, ct).ConfigureAwait(false);
    }

    private async Task<bool> VerifyCommittedPostingAsync(ManualJournalMutationIntent intent, bool requirePresent, CancellationToken ct)
    {
        if (intent.After.Any(static draft => draft.AssetAccountingPostingResult is not null))
            return await VerifyCommittedAssetPostingAsync(intent, ct).ConfigureAwait(false);
        if (intent.Posting is not { } write)
            return false;
        var store = _journalStore ?? throw new InvalidOperationException("The journal store is required for manual posting recovery.");
        var collisions = await store.FindPostingIdentityCollisionsAsync(LedgerPostingIdentity.FromWrite(write), ct).ConfigureAwait(false);
        if (collisions.Count == 0)
        {
            if (requirePresent)
                throw new InvalidOperationException("The manual journal command has no retained journal entry.");
            return false;
        }
        foreach (var entry in collisions)
            DurableLedgerPostingTarget.VerifyRetainedEntry(entry, write);
        return true;
    }

    private static bool DraftMatches(ManualJournalEntryDraftDto? actual, ManualJournalEntryDraftDto? expected)
        => actual is null ? expected is null : expected is not null && Hash(actual) == Hash(expected);

    private static string FingerprintRequest(JsonElement request, string? salt)
    {
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream))
            WriteCanonical(request, writer, null);
        return Sha256Digest.ComputeUtf8(System.Text.Encoding.UTF8.GetString(stream.ToArray()) + salt);
    }

    private static void WriteCanonical(JsonElement value, Utf8JsonWriter writer, string? property)
    {
        switch (value.ValueKind)
        {
            case JsonValueKind.Object:
                writer.WriteStartObject();
                foreach (var item in value.EnumerateObject().OrderBy(x => x.Name, StringComparer.Ordinal))
                {
                    writer.WritePropertyName(item.Name);
                    WriteCanonical(item.Value, writer, item.Name);
                }
                writer.WriteEndObject();
                break;
            case JsonValueKind.Array:
                writer.WriteStartArray();
                foreach (var item in value.EnumerateArray())
                    WriteCanonical(item, writer, null);
                writer.WriteEndArray();
                break;
            case JsonValueKind.String when property is "FundProfileId" or "TenantId" or "CompanyId" or "Actor" or "CorrelationId":
                writer.WriteStringValue(NormalizeOptional(value.GetString())?.ToUpperInvariant());
                break;
            default:
                value.WriteTo(writer);
                break;
        }
    }
}

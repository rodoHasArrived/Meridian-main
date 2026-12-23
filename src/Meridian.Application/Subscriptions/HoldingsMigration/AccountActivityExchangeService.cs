using System.Text.Json;
using System.Text.Json.Serialization;
using Meridian.Application.UI;
using Meridian.Contracts.Integrity;
using Meridian.Contracts.SecurityMaster;
using Meridian.Storage.Archival;

namespace Meridian.Application.Subscriptions.HoldingsMigration;

/// <summary>
/// File-based account-activity exchange: revisioned mapping profiles, read-only retained stages
/// classified against the account's activity register, hash-bound retention of source observations,
/// canonical export and the opening → activity → closing roll-forward reconciliation.
/// The register holds source observations only. Retaining activity grants no posting authority and
/// changes no position, cash balance, ledger journal or closed period.
/// </summary>
public sealed class AccountActivityExchangeService(
    ConfigStore configuration, HoldingsMigrationService holdings, ISecurityResolver? securities = null)
{
    public const int MaxCancellationReason = 500;

    public async Task<AccountActivityProfileRecord> SaveProfileAsync(
        string tenantId, string companyId, AccountActivityProfile profile, string actor, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(profile);
        ArgumentException.ThrowIfNullOrWhiteSpace(actor);
        var errors = AccountActivityProfiles.Validate(profile);
        if (errors.Count > 0)
            throw new ArgumentException(string.Join(" ", errors));
        var path = ProfilePath(tenantId, companyId, profile.ProfileId);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        await using var lease = await HoldingsMigrationService.AcquireLeaseAsync(path + ".lock", ct);
        var history = File.Exists(path) ? await ReadProfileHistoryAsync(path, ct) : [];
        var hash = AccountActivityProfiles.Hash(profile);
        if (history.LastOrDefault() is { } latest && latest.ProfileHash == hash)
            return latest;
        var record = new AccountActivityProfileRecord(profile, history.Count + 1, hash, actor, DateTimeOffset.UtcNow);
        await AtomicFileWriter.WriteAsync(path, JsonSerializer.Serialize(history.Append(record).ToArray(),
            AccountActivityJsonContext.Default.AccountActivityProfileRecordArray), ct);
        return record;
    }

    /// <summary>The latest revision, or a named historical revision for evidence review.</summary>
    public async Task<AccountActivityProfileRecord?> GetProfileAsync(
        string tenantId, string companyId, string profileId, int? revision = null, CancellationToken ct = default)
    {
        if (AccountActivityProfiles.BuiltIn.FirstOrDefault(record => record.Profile.ProfileId == profileId) is { } builtIn)
            return revision is null or 1 ? builtIn : null;
        if (!HoldingsMigrationProfiles.IsValidProfileId(profileId))
            throw new ArgumentException("Profile id must be 1-64 lowercase letters, digits or hyphens.");
        var path = ProfilePath(tenantId, companyId, profileId);
        if (!File.Exists(path))
            return null;
        var history = await ReadProfileHistoryAsync(path, ct);
        return revision is null ? history.LastOrDefault() : history.SingleOrDefault(r => r.Revision == revision);
    }

    /// <summary>
    /// Interprets one file and classifies it against the register of its source system and account.
    /// Restaging identical bytes through the same profile revision against the same register head
    /// returns the retained stage unchanged.
    /// </summary>
    public async Task<AccountActivityStage> StageAsync(
        string tenantId, string companyId, string actor, string profileId, string fileName, Stream content, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(content);
        var profile = await GetProfileAsync(tenantId, companyId, profileId, null, ct)
            ?? throw new ArgumentException($"Mapping profile '{profileId}' does not exist.");
        var bytes = await HoldingsMigrationService.ReadBoundedAsync(content, HoldingsSnapshotStager.MaxSourceBytes, ct);
        var now = DateTimeOffset.UtcNow;
        var stage = AccountActivityStager.Stage(bytes, fileName, profile, AccountActivityRegisterSnapshot.Empty, tenantId, companyId, actor, now);
        if (stage.AccountId is not null)
        {
            var register = await ReadRegisterAsync(RegisterPath(tenantId, companyId, profile.Profile.SourceSystem, stage.AccountId), ct);
            if (register.Entries.Count > 0)
                stage = AccountActivityStager.Stage(bytes, fileName, profile, register, tenantId, companyId, actor, now);
        }
        var path = StagePath(tenantId, companyId, stage.StageId);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        await using var lease = await HoldingsMigrationService.AcquireLeaseAsync(path + ".lock", ct);
        if (File.Exists(path))
            return await ReadStageAsync(path, ct);
        stage = Seal(stage);
        await AtomicFileWriter.WriteAsync(path, JsonSerializer.Serialize(stage, AccountActivityJsonContext.Default.AccountActivityStage), ct);
        return stage;
    }

    public async Task<AccountActivityStage?> GetStageAsync(string tenantId, string companyId, string stageId, CancellationToken ct = default)
    {
        var path = StagePath(tenantId, companyId, stageId);
        if (!File.Exists(path))
            return null;
        var stage = await ReadStageAsync(path, ct);
        if (stage.TenantId != tenantId || stage.CompanyId != companyId || stage.StageId != stageId)
            throw new InvalidDataException("The retained stage belongs to another scope.");
        return stage;
    }

    /// <summary>Headers of the most recently staged files in this scope, so a stage can be found again without its id.</summary>
    public async Task<AccountActivityStageList> ListStagesAsync(string tenantId, string companyId, int? limit = null, CancellationToken ct = default)
    {
        var (stages, truncated, unreadable) = await ExchangeStageListing.ReadAsync(Path.Combine(Root(tenantId, companyId), "stages"),
            tenantId, companyId, limit, AccountActivityJsonContext.Default.AccountActivityStageSummary, ct);
        return new AccountActivityStageList(stages, truncated, unreadable);
    }

    /// <summary>The latest revision of every saved profile, after the built-in profiles.</summary>
    public async Task<AccountActivityProfileList> ListProfilesAsync(string tenantId, string companyId, CancellationToken ct = default)
    {
        var profiles = new List<AccountActivityProfileRecord>(AccountActivityProfiles.BuiltIn);
        var unreadable = 0;
        var directory = Path.Combine(Root(tenantId, companyId), "profiles");
        if (Directory.Exists(directory))
        {
            foreach (var path in Directory.GetFiles(directory, "*.json").Order(StringComparer.Ordinal))
            {
                try
                {
                    if ((await ReadProfileHistoryAsync(path, ct)).LastOrDefault() is { } latest)
                        profiles.Add(latest);
                    else
                        unreadable++;
                }
                catch (Exception ex) when (ex is JsonException or InvalidDataException or IOException or UnauthorizedAccessException)
                {
                    unreadable++;
                }
            }
        }
        return new AccountActivityProfileList(profiles, unreadable);
    }

    /// <summary>
    /// Whether this preview is retained, still retainable, or outdated, derived from the register and the
    /// current profile revision. Read-only: <see cref="RetainAsync"/> repeats every check under its leases.
    /// </summary>
    public async Task<AccountActivityStageRetention> GetRetentionAsync(AccountActivityStage stage, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(stage);
        if (stage.Status == ActivityStageStatus.Blocked || stage.AccountId is null)
            return new(stage.StageId, AccountActivityRetentionState.Blocked,
                "The stage has file-level blocking diagnostics; correct the file and restage.", 0, null);
        var register = await ReadRegisterAsync(RegisterPath(stage.TenantId, stage.CompanyId, stage.SourceSystem, stage.AccountId), ct);
        var entries = register.Entries.Count;
        if (PriorReceipt(stage, register) is { } receipt)
            return new(stage.StageId, AccountActivityRetentionState.Retained,
                "This stage's new transactions and corrections are in the account's activity register.", entries, receipt);
        var profile = await GetProfileAsync(stage.TenantId, stage.CompanyId, stage.ProfileId, null, ct);
        if (profile is null || profile.Revision != stage.ProfileRevision || profile.ProfileHash != stage.ProfileHash)
            return new(stage.StageId, AccountActivityRetentionState.Outdated,
                $"Mapping profile {stage.ProfileId} changed after this preview; restage the file and review it again.", entries, null);
        if (!Sha256Digest.FixedEquals(register.HeadHash, stage.RegisterHeadHash))
            return new(stage.StageId, AccountActivityRetentionState.Outdated,
                "The account's activity register changed after this preview; restage the file so its rows are classified against the current register.", entries, null);
        // A stage whose only finding is a transaction the source dropped is still open: the operator may cancel it.
        return stage.Rows.Any(r => r.IsRetainable) || stage.NotInFile is { Count: > 0 }
            ? new(stage.StageId, AccountActivityRetentionState.Open, "Nothing from this stage has been retained yet.", entries, null)
            : new(stage.StageId, AccountActivityRetentionState.NothingToRetain,
                "The stage holds no new transaction, correction or higher revision, so retaining it would append nothing.", entries, null);
    }

    /// <summary>
    /// Appends exactly the previewed new transactions and corrections to the account's register, and a
    /// cancellation for each transaction the operator names from the stage's not-in-file list.
    /// The caller's stage hash, the profile's current revision and the register head the preview was
    /// classified against must all still hold; otherwise the file must be restaged and reviewed.
    /// Retrying a retained stage appends nothing.
    /// </summary>
    public async Task<AccountActivityRetentionReceipt> RetainAsync(
        AccountActivityStage stage, AccountActivityRetainRequest request, string actor, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(stage);
        ArgumentNullException.ThrowIfNull(request);
        ArgumentException.ThrowIfNullOrWhiteSpace(actor);
        if (!Sha256Digest.FixedEquals(stage.StageHash, request.ExpectedStageHash ?? string.Empty))
            throw new InvalidOperationException("The previewed stage does not match this request; review the current stage and retain its hash.");
        if (stage.Status == ActivityStageStatus.Blocked || stage.AccountId is null)
            throw new InvalidOperationException("The stage has file-level blocking diagnostics; correct the file and restage.");
        if (stage.Status == ActivityStageStatus.ReadyWithExclusions && !request.RetainWithExclusions)
            throw new InvalidOperationException(
                "Some rows are rejected or conflict with retained activity. Retain the other rows explicitly (retainWithExclusions), or correct the file and restage.");
        var (cancel, reason) = ReadCancellations(stage, request);
        // Lock order: profile, then register. Holding the profile lease through the append keeps a
        // concurrent profile save from landing between the revision check and the write.
        FileStream? profileLease = null;
        if (AccountActivityProfiles.BuiltIn.All(record => record.Profile.ProfileId != stage.ProfileId))
        {
            var profilePath = ProfilePath(stage.TenantId, stage.CompanyId, stage.ProfileId);
            Directory.CreateDirectory(Path.GetDirectoryName(profilePath)!);
            profileLease = await HoldingsMigrationService.AcquireLeaseAsync(profilePath + ".lock", ct);
        }
        await using var heldProfileLease = profileLease;
        var current = await GetProfileAsync(stage.TenantId, stage.CompanyId, stage.ProfileId, null, ct)
            ?? throw new InvalidOperationException("The stage's mapping profile no longer exists; restage the file.");
        if (current.Revision != stage.ProfileRevision || current.ProfileHash != stage.ProfileHash)
            throw new InvalidOperationException(
                $"Mapping profile {stage.ProfileId} changed from revision {stage.ProfileRevision} to {current.Revision} after this preview; restage the file and review it again.");

        var path = RegisterPath(stage.TenantId, stage.CompanyId, stage.SourceSystem, stage.AccountId);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        await using var lease = await HoldingsMigrationService.AcquireLeaseAsync(path + ".lock", ct);
        var register = await ReadRegisterAsync(path, ct);
        if (PriorReceipt(stage, register) is { } prior)
        {
            var recorded = register.Entries.Where(e => e.StageId == stage.StageId && e.Cancellation is not null).Select(e => e.SourceTransactionId);
            if (cancel.Any(c => !recorded.Contains(c.SourceTransactionId, StringComparer.Ordinal)))
                throw new InvalidOperationException("This stage is already retained without those cancellations; stage the file again to cancel them.");
            return prior;
        }
        var retainable = stage.Rows.Where(r => r.IsRetainable).ToArray();
        var (unchanged, excluded) = UnappendedCounts(stage);
        if (!Sha256Digest.FixedEquals(register.HeadHash, stage.RegisterHeadHash))
            throw new InvalidOperationException(
                "The account's activity register changed after this preview; restage the file so new, unchanged and corrected rows are classified against the current register.");

        var entries = register.Entries.ToList();
        var previous = register.HeadHash;
        var at = DateTimeOffset.UtcNow;
        void Append(StagedActivityRow row, string? supersedes, ActivityCancellation? cancellation)
        {
            var entry = new AccountActivityRegisterEntry(entries.Count + 1, row.SourceTransactionId!, row.SourceRevision, row.ContentHash!,
                supersedes, row, stage.StageId, stage.StageHash, stage.ProfileId, stage.ProfileRevision,
                stage.SourceContentHash, actor, at, previous, string.Empty)
            { Cancellation = cancellation };
            entry = entry with { EntryHash = EntryHash(entry) };
            entries.Add(entry);
            previous = entry.EntryHash;
        }
        foreach (var row in retainable)
            Append(row, row.SupersedesContentHash, null);
        var latest = register.Latest();
        foreach (var cancelled in cancel)
        {
            // The register head is the one the preview read, so the observation being cancelled is the one reviewed.
            var observed = latest[cancelled.SourceTransactionId];
            Append(observed.Row, observed.ContentHash, new ActivityCancellation(reason!));
        }
        if (retainable.Length + cancel.Count > 0)
            await AtomicFileWriter.WriteAsync(path, JsonSerializer.Serialize(entries.ToArray(),
                AccountActivityJsonContext.Default.AccountActivityRegisterEntryArray), ct);
        return new AccountActivityRetentionReceipt(stage.StageId, stage.StageHash, stage.SourceSystem, stage.AccountId, false,
            retainable.Count(r => r.Classification == ActivityRegisterClassification.New),
            retainable.Count(r => r.Classification == ActivityRegisterClassification.Revision),
            unchanged, excluded, register.HeadHash, previous, entries.Count, actor, at)
        {
            AcknowledgedRevisions = retainable.Count(r => r.Classification == ActivityRegisterClassification.Unchanged),
            Cancelled = cancel.Count
        };
    }

    /// <summary>The named cancellations, each of which must be on the reviewed stage's not-in-file list.</summary>
    private static (IReadOnlyList<RetainedActivityNotInFile> Cancel, string? Reason) ReadCancellations(AccountActivityStage stage, AccountActivityRetainRequest request)
    {
        var ids = (request.CancelTransactionIds ?? []).Distinct(StringComparer.Ordinal).ToArray();
        var reason = request.CancellationReason?.Trim();
        if (ids.Length == 0)
            return ([], null);
        if (string.IsNullOrEmpty(reason) || reason.Length > MaxCancellationReason)
            throw new ArgumentException($"State why the transactions are cancelled (1-{MaxCancellationReason} characters).");
        var offered = (stage.NotInFile ?? []).ToDictionary(m => m.SourceTransactionId, StringComparer.Ordinal);
        if (ids.FirstOrDefault(id => !offered.ContainsKey(id)) is { } other)
            throw new ArgumentException($"'{other}' is not among the retained transactions this file leaves out, so it cannot be cancelled from this stage.");
        return (ids.Select(id => offered[id]).ToArray(), reason);
    }

    /// <summary>Rows a retention does not append: unchanged observations, and rows excluded by a diagnostic.</summary>
    private static (int Unchanged, int Excluded) UnappendedCounts(AccountActivityStage stage)
    {
        var unchanged = stage.Rows.Count(r => r.Classification == ActivityRegisterClassification.Unchanged && !r.IsRetainable);
        var retainable = stage.Rows.Count(r => r.IsRetainable);
        return (unchanged, stage.Rows.Count(r => r.Disposition != ActivityRowDisposition.Superseded) - retainable - unchanged);
    }

    /// <summary>The receipt of an earlier retention of this stage, rebuilt from its register entries; null when there is none.</summary>
    private static AccountActivityRetentionReceipt? PriorReceipt(AccountActivityStage stage, AccountActivityRegisterSnapshot register)
    {
        var all = register.Entries.Where(e => e.StageId == stage.StageId).ToArray();
        if (all.Length == 0)
            return null;
        var prior = all.Where(e => e.Cancellation is null).ToArray();
        var (unchanged, excluded) = UnappendedCounts(stage);
        return new AccountActivityRetentionReceipt(stage.StageId, stage.StageHash, stage.SourceSystem, stage.AccountId!, true,
            prior.Count(e => e.Row.Classification == ActivityRegisterClassification.New),
            prior.Count(e => e.Row.Classification == ActivityRegisterClassification.Revision), unchanged, excluded,
            all[0].PreviousEntryHash, register.HeadHash, register.Entries.Count, all[0].RetainedBy, all[0].RetainedAtUtc)
        {
            AcknowledgedRevisions = prior.Count(e => e.Row.Classification == ActivityRegisterClassification.Unchanged),
            Cancelled = all.Length - prior.Length
        };
    }

    public Task<AccountActivityRegisterSnapshot> GetRegisterAsync(
        string tenantId, string companyId, string sourceSystem, string accountId, CancellationToken ct = default)
        => ReadRegisterAsync(RegisterPath(tenantId, companyId, sourceSystem, accountId), ct);

    /// <summary>
    /// Rolls an opening holdings stage forward through one activity source (a stage, or the retained
    /// register of a source system) and compares the result with a closing holdings stage. Read-only.
    /// </summary>
    public async Task<AccountActivityRollForwardReport> RollForwardAsync(
        string tenantId, string companyId, string openingStageId, string closingStageId, ActivityCashDateBasis cashDateBasis,
        string? activityStageId, string? activitySourceSystem, CancellationToken ct = default,
        ExchangeIdentityBasis identityBasis = ExchangeIdentityBasis.SourceIdentifiers)
    {
        if ((activityStageId is null) == (activitySourceSystem is null))
            throw new ArgumentException("Name exactly one activity source: an activity stage, or the source system whose retained register to read.");
        var opening = await holdings.GetStageAsync(tenantId, companyId, openingStageId, ct)
            ?? throw new ArgumentException("The opening holdings stage does not exist.");
        var closing = await holdings.GetStageAsync(tenantId, companyId, closingStageId, ct)
            ?? throw new ArgumentException("The closing holdings stage does not exist.");
        if (opening.AccountId is null)
            throw new ArgumentException("The opening holdings stage has no single account.");
        IReadOnlyCollection<StagedActivityRow> rows;
        string label;
        var cancelled = 0;
        var excluded = 0;
        if (activityStageId is not null)
        {
            var stage = await GetStageAsync(tenantId, companyId, activityStageId, ct)
                ?? throw new ArgumentException("The activity stage does not exist.");
            if (stage.Status == ActivityStageStatus.Blocked)
                throw new ArgumentException("The activity stage is blocked; correct the file and restage.");
            if (stage.AccountId != opening.AccountId)
                throw new ArgumentException($"The activity stage describes account '{stage.AccountId}', not '{opening.AccountId}'.");
            // The stage keeps the classification it was previewed with; a cancellation recorded since still applies.
            var latest = (await GetRegisterAsync(tenantId, companyId, stage.SourceSystem, opening.AccountId, ct)).Latest();
            bool CancelledSince(StagedActivityRow row) => latest.TryGetValue(row.SourceTransactionId!, out var entry)
                && entry.Cancellation is not null && row.SourceRevision <= entry.SourceRevision;
            var effective = stage.Rows.Where(r => r.IsEffective).ToArray();
            rows = effective.Where(r => !CancelledSince(r)).ToArray();
            cancelled = effective.Length - rows.Count + stage.Rows.Count(r => r.Classification == ActivityRegisterClassification.Cancelled);
            excluded = stage.Rows.Count(r => r.IsExcluded && r.Disposition != ActivityRowDisposition.Duplicate
                && r.Classification != ActivityRegisterClassification.Cancelled);
            label = $"activity-stage:{stage.StageId} ({stage.SourceSystem}/{stage.SourceFileName})";
        }
        else
        {
            var register = await GetRegisterAsync(tenantId, companyId, activitySourceSystem!, opening.AccountId, ct);
            rows = register.Effective().Select(e => e.Row).ToArray();
            cancelled = register.Latest().Count - rows.Count;
            label = $"activity-register:{activitySourceSystem}/{opening.AccountId} (head {register.HeadHash[..12]}, {register.Entries.Count} observations)";
        }
        var identities = await ExchangeIdentityResolver.ResolveAsync(securities, identityBasis,
            opening.ControlTotals.Instruments.Select(i => ((string?)i.InstrumentIdType, (string?)i.InstrumentId, opening.AsOfDate ?? default))
                .Concat(closing.ControlTotals.Instruments.Select(i => ((string?)i.InstrumentIdType, (string?)i.InstrumentId, closing.AsOfDate ?? default)))
                .Concat(rows.Where(r => r.PositionDelta is not null && r.TradeDate > opening.AsOfDate && r.TradeDate <= closing.AsOfDate)
                    .Select(r => (r.InstrumentIdType, r.InstrumentId, r.TradeDate!.Value))), ct);
        var report = AccountActivityRollForward.Reconcile(opening, label, rows, closing, cashDateBasis, identities);
        var notes = report.Notes.ToList();
        if (cancelled > 0)
            notes.Add($"{cancelled} transactions are recorded as cancelled by the source and are not applied.");
        if (excluded > 0)
            notes.Add($"{excluded} rejected, conflicting or stale rows of this file are not applied; see the rejection report.");
        return report with { Notes = notes };
    }

    public static string EntryHash(AccountActivityRegisterEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        return Sha256Digest.Compute(JsonSerializer.SerializeToUtf8Bytes(entry with { EntryHash = string.Empty },
            AccountActivityJsonContext.Default.AccountActivityRegisterEntry));
    }

    private static async Task<AccountActivityRegisterSnapshot> ReadRegisterAsync(string path, CancellationToken ct)
    {
        if (!File.Exists(path))
            return AccountActivityRegisterSnapshot.Empty;
        await using var stream = File.OpenRead(path);
        var entries = await JsonSerializer.DeserializeAsync(stream, AccountActivityJsonContext.Default.AccountActivityRegisterEntryArray, ct)
            ?? throw new InvalidDataException("The retained activity register is unreadable.");
        var previous = AccountActivityRegisterSnapshot.GenesisHash;
        for (var i = 0; i < entries.Length; i++)
        {
            var entry = entries[i];
            if (entry.Sequence != i + 1 || entry.PreviousEntryHash != previous || entry.EntryHash != EntryHash(entry)
                || entry.ContentHash != AccountActivityStager.ContentHash(entry.Row) || entry.Row.SourceTransactionId != entry.SourceTransactionId)
                throw new InvalidDataException($"The retained activity register failed its hash-chain check at entry {i + 1}.");
            previous = entry.EntryHash;
        }
        return new AccountActivityRegisterSnapshot(previous, entries);
    }

    private static AccountActivityStage Seal(AccountActivityStage stage)
    {
        var unsealed = stage with { EvidenceHash = null };
        return unsealed with
        {
            EvidenceHash = Sha256Digest.Compute(JsonSerializer.SerializeToUtf8Bytes(unsealed, AccountActivityJsonContext.Default.AccountActivityStage))
        };
    }

    private static async Task<AccountActivityStage> ReadStageAsync(string path, CancellationToken ct)
    {
        await using var stream = File.OpenRead(path);
        var stage = await JsonSerializer.DeserializeAsync(stream, AccountActivityJsonContext.Default.AccountActivityStage, ct)
            ?? throw new InvalidDataException("The retained stage is unreadable.");
        if (stage.EvidenceHash is null || !Sha256Digest.FixedEquals(Seal(stage).EvidenceHash, stage.EvidenceHash))
            throw new InvalidDataException("The retained stage failed its content-hash check.");
        return stage;
    }

    private static async Task<IReadOnlyList<AccountActivityProfileRecord>> ReadProfileHistoryAsync(string path, CancellationToken ct)
    {
        await using var stream = File.OpenRead(path);
        var history = await JsonSerializer.DeserializeAsync(stream, AccountActivityJsonContext.Default.AccountActivityProfileRecordArray, ct)
            ?? throw new InvalidDataException("The retained profile history is unreadable.");
        for (var i = 0; i < history.Length; i++)
        {
            if (history[i].Revision != i + 1 || history[i].ProfileHash != AccountActivityProfiles.Hash(history[i].Profile))
                throw new InvalidDataException("The retained profile history failed its revision or content-hash check.");
        }
        return history;
    }

    private string Root(string tenantId, string companyId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tenantId);
        ArgumentException.ThrowIfNullOrWhiteSpace(companyId);
        return Path.Combine(configuration.GetDataRoot(), "account-activity-exchange", Sha256Digest.ComputeUtf8(tenantId + "\n" + companyId));
    }

    private string ProfilePath(string tenantId, string companyId, string profileId)
        => Path.Combine(Root(tenantId, companyId), "profiles", profileId + ".json");

    private string RegisterPath(string tenantId, string companyId, string sourceSystem, string accountId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sourceSystem);
        ArgumentException.ThrowIfNullOrWhiteSpace(accountId);
        return Path.Combine(Root(tenantId, companyId), "registers", Sha256Digest.ComputeUtf8(sourceSystem + "\n" + accountId) + ".json");
    }

    private string StagePath(string tenantId, string companyId, string stageId)
    {
        if (stageId.Length != 32 || !stageId.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f'))
            throw new ArgumentException("A stage id is 32 lowercase hexadecimal characters.");
        return Path.Combine(Root(tenantId, companyId), "stages", stageId + ".json");
    }
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, UseStringEnumConverter = true)]
[JsonSerializable(typeof(AccountActivityProfile))]
[JsonSerializable(typeof(AccountActivityProfileRecord))]
[JsonSerializable(typeof(AccountActivityProfileRecord[]))]
[JsonSerializable(typeof(AccountActivityStage))]
[JsonSerializable(typeof(AccountActivityStageSummary))]
[JsonSerializable(typeof(AccountActivityStageList))]
[JsonSerializable(typeof(AccountActivityProfileList))]
[JsonSerializable(typeof(AccountActivityStageRetention))]
[JsonSerializable(typeof(AccountActivityRegisterEntry))]
[JsonSerializable(typeof(AccountActivityRegisterEntry[]))]
[JsonSerializable(typeof(AccountActivityRetainRequest))]
[JsonSerializable(typeof(AccountActivityRetentionReceipt))]
[JsonSerializable(typeof(AccountActivityRollForwardReport))]
[JsonSerializable(typeof(AccountActivityJournalRequest))]
[JsonSerializable(typeof(AccountActivityJournalAcceptRequest))]
[JsonSerializable(typeof(AccountActivityJournalPreview))]
[JsonSerializable(typeof(AccountActivityJournalReceipt))]
public partial class AccountActivityJsonContext : JsonSerializerContext;

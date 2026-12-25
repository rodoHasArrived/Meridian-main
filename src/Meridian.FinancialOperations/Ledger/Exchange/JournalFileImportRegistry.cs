using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Meridian.Contracts.Integrity;
using Meridian.Contracts.Ledger;
using Meridian.FinancialOperations.FileExchange;
using Meridian.Storage.Archival;

namespace Meridian.FinancialOperations.Ledger.Exchange;

/// <summary>Who a retained profile or receipt belongs to. Tenant and company come from the session, never the request body.</summary>
public sealed record JournalFileImportScope(string? TenantId, string? CompanyId, string FundProfileId);

/// <summary>
/// Retains journal import profiles as append-only revisions, and a receipt for every acceptance, per
/// tenant, company and fund. Neither has any accounting effect: a profile describes a file, and a
/// receipt describes drafts that still need approval.
/// </summary>
public sealed class JournalFileImportRegistry
{
    public const int MaxAccountMappings = 10_000;
    public const int MaxProfileTextLength = 400;
    public const int DefaultReceiptLimit = 25;
    public const int MaxReceiptLimit = 200;

    /// <summary>Ids of Meridian's own profiles, and the literal route segment of the built-in one.</summary>
    private const string ReservedPrefix = "meridian.";
    private const string ReservedRouteId = "general-ledger-v1";

    private static readonly Regex ProfileIdPattern = new("^[a-z0-9][a-z0-9._-]{0,63}$", RegexOptions.CultureInvariant);
    private readonly string _root;
    private readonly TimeProvider _clock;

    public JournalFileImportRegistry(string root, TimeProvider? clock = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(root);
        _root = root;
        _clock = clock ?? TimeProvider.System;
    }

    /// <summary>
    /// Saves the next revision. Saving unchanged content returns the current revision. A change made
    /// against an older revision is refused, so one operator's mapping never silently replaces another's.
    /// </summary>
    public async Task<JournalFileImportProfileRecordDto> SaveProfileAsync(JournalFileImportScope scope, JournalFileImportProfileDto profile,
        int expectedRevision, string actor, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(profile);
        ArgumentException.ThrowIfNullOrWhiteSpace(actor);
        profile = ValidateForSaving(profile);
        var path = ProfilePath(scope, profile.ProfileId);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        await using var lease = await AcquireLeaseAsync(path + ".lock", ct).ConfigureAwait(false);
        var history = File.Exists(path) ? await ReadHistoryAsync(path, ct).ConfigureAwait(false) : [];
        var latest = history.LastOrDefault();
        if (latest is not null && SameContent(latest.Profile, profile))
            return latest;
        if ((latest?.Profile.Revision ?? 0) != expectedRevision)
            throw new InvalidOperationException(latest is null
                ? $"Profile '{profile.ProfileId}' does not exist yet; save it as a new profile."
                : $"Profile '{profile.ProfileId}' is at revision {latest.Profile.Revision}, not {expectedRevision}. Open the current revision and make the change there.");
        if (latest is not null && latest.Profile.SourceNamespace != profile.SourceNamespace)
            throw new InvalidOperationException(
                $"Profile '{profile.ProfileId}' identifies its journals under '{latest.Profile.SourceNamespace}'. Changing that would make every journal already imported look new. Create a new profile for a different ledger.");
        var numbered = profile with { Revision = history.Length + 1 };
        var record = new JournalFileImportProfileRecordDto(numbered, JournalFileStaging.ProfileFingerprint(numbered), actor, _clock.GetUtcNow());
        await AtomicFileWriter.WriteAsync(path, JsonSerializer.Serialize([.. history, record],
            JournalFileImportRegistryJsonContext.Default.JournalFileImportProfileRecordDtoArray), ct).ConfigureAwait(false);
        return record;
    }

    /// <summary>The current revision, or the named one; null when it is not retained.</summary>
    public async Task<JournalFileImportProfileRecordDto?> GetProfileAsync(JournalFileImportScope scope, string profileId,
        int? revision = null, CancellationToken ct = default)
    {
        if (!ProfileIdPattern.IsMatch(profileId ?? ""))
            return null;
        var path = ProfilePath(scope, profileId!);
        if (!File.Exists(path))
            return null;
        var history = await ReadHistoryAsync(path, ct).ConfigureAwait(false);
        return revision is null ? history.LastOrDefault() : history.SingleOrDefault(record => record.Profile.Revision == revision);
    }

    public async Task<JournalFileImportProfileListDto> ListProfilesAsync(JournalFileImportScope scope, CancellationToken ct = default)
    {
        var profiles = new List<JournalFileImportProfileRecordDto>();
        var unreadable = 0;
        foreach (var path in Files(Path.Combine(ScopeRoot(scope), "profiles"), "p-*.json").Order(StringComparer.Ordinal))
        {
            try
            {
                profiles.Add((await ReadHistoryAsync(path, ct).ConfigureAwait(false))[^1]);
            }
            catch (Exception ex) when (IsUnreadable(ex))
            {
                unreadable++;
            }
        }
        return new(profiles, unreadable);
    }

    /// <summary>Writes a receipt, or replaces the same receipt with its outcome.</summary>
    public async Task RetainReceiptAsync(JournalFileImportScope scope, JournalFileImportReceiptRecordDto receipt, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(receipt);
        var directory = Path.Combine(ScopeRoot(scope), "receipts");
        Directory.CreateDirectory(directory);
        // The start time leads the name, so the newest receipts are found without opening every file.
        var name = $"r-{receipt.StartedAtUtc.UtcTicks.ToString("D19", CultureInfo.InvariantCulture)}-{receipt.LedgerBookId:N}-{receipt.ReceiptId}.json";
        await AtomicFileWriter.WriteAsync(Path.Combine(directory, name),
            JsonSerializer.Serialize(Seal(receipt), JournalFileImportRegistryJsonContext.Default.JournalFileImportReceiptRecordDto), ct).ConfigureAwait(false);
    }

    public async Task<JournalFileImportReceiptListDto> ListReceiptsAsync(JournalFileImportScope scope, Guid ledgerBookId,
        int? limit = null, CancellationToken ct = default)
    {
        var take = Math.Clamp(limit ?? DefaultReceiptLimit, 1, MaxReceiptLimit);
        var paths = Files(Path.Combine(ScopeRoot(scope), "receipts"), $"r-*-{ledgerBookId:N}-*.json")
            .OrderDescending(StringComparer.Ordinal).ToArray();
        var receipts = new List<JournalFileImportReceiptRecordDto>();
        var unreadable = 0;
        foreach (var path in paths.Take(take))
        {
            try
            {
                await using var stream = File.OpenRead(path);
                var receipt = await JsonSerializer.DeserializeAsync(stream, JournalFileImportRegistryJsonContext.Default.JournalFileImportReceiptRecordDto, ct).ConfigureAwait(false)
                    ?? throw new InvalidDataException("The retained receipt is empty.");
                if (receipt.EvidenceHash is null || !Sha256Digest.FixedEquals(Seal(receipt).EvidenceHash, receipt.EvidenceHash))
                    throw new InvalidDataException("The retained receipt failed its content-hash check.");
                receipts.Add(receipt);
            }
            catch (Exception ex) when (IsUnreadable(ex))
            {
                unreadable++;
            }
        }
        return new(receipts, paths.Length > take, unreadable);
    }

    private static JournalFileImportProfileDto ValidateForSaving(JournalFileImportProfileDto profile)
    {
        profile = JournalFileStaging.Normalize(profile) with { Revision = 1, DisplayName = Meridian.Contracts.Text.TextPrimitives.NormalizeOptional(profile.DisplayName) };
        if (!ProfileIdPattern.IsMatch(profile.ProfileId))
            throw new ArgumentException("The profile id must be 1-64 lowercase letters, digits, '.', '_' or '-'.");
        if (profile.ProfileId.StartsWith(ReservedPrefix, StringComparison.Ordinal) || profile.ProfileId == ReservedRouteId)
            throw new ArgumentException($"Profile id '{profile.ProfileId}' is reserved for Meridian's own profiles. Choose another id.");
        JournalFileStaging.ValidateProfile(profile);
        foreach (var format in profile.DateFormats)
        {
            if (ExchangeDateFormat.Problem(format) is { } problem)
                throw new ArgumentException($"Date format '{format}': {problem}");
        }
        if (profile.AccountMappings.Count > MaxAccountMappings)
            throw new ArgumentException($"A profile holds at most {MaxAccountMappings} account mappings.");
        string?[] texts = [profile.DisplayName, profile.JournalIdColumn, profile.AccountingDateColumn, profile.AccountColumn, profile.DebitColumn,
            profile.CreditColumn, profile.AmountColumn, profile.CurrencyColumn, profile.JournalMemoColumn, profile.LineMemoColumn,
            profile.SchemaVersionColumn, profile.RequiredSchemaVersion];
        if (texts.Concat(profile.DateFormats).Concat(profile.AccountMappings.SelectMany(mapping => new[] { mapping.ExternalAccount, mapping.AccountPath }))
            .Any(text => text?.Length > MaxProfileTextLength))
            throw new ArgumentException($"A profile value is longer than {MaxProfileTextLength} characters.");
        return profile with
        {
            AccountMappings = profile.AccountMappings
                .Select(mapping => new JournalFileAccountMappingDto(mapping.ExternalAccount.Trim(), mapping.AccountPath.Trim()))
                .DistinctBy(mapping => mapping.ExternalAccount, StringComparer.Ordinal)
                .OrderBy(mapping => mapping.ExternalAccount, StringComparer.Ordinal).ToArray()
        };
    }

    private static bool SameContent(JournalFileImportProfileDto left, JournalFileImportProfileDto right)
        => left.DisplayName == right.DisplayName
            && JournalFileStaging.ProfileFingerprint(left with { Revision = 1 }) == JournalFileStaging.ProfileFingerprint(right with { Revision = 1 });

    private static async Task<JournalFileImportProfileRecordDto[]> ReadHistoryAsync(string path, CancellationToken ct)
    {
        JournalFileImportProfileRecordDto[]? history;
        try
        {
            await using var stream = File.OpenRead(path);
            history = await JsonSerializer.DeserializeAsync(stream, JournalFileImportRegistryJsonContext.Default.JournalFileImportProfileRecordDtoArray, ct).ConfigureAwait(false);
        }
        catch (JsonException ex)
        {
            throw new InvalidDataException("The retained profile history is not readable JSON.", ex);
        }
        if (history is not { Length: > 0 })
            throw new InvalidDataException("The retained profile history is empty.");
        for (var i = 0; i < history.Length; i++)
        {
            if (history[i]?.Profile?.AccountMappings is null || history[i].Profile.Revision != i + 1 || history[i].ProfileFingerprint != JournalFileStaging.ProfileFingerprint(history[i].Profile))
                throw new InvalidDataException("The retained profile history failed its revision or content check.");
        }
        return history;
    }

    private static JournalFileImportReceiptRecordDto Seal(JournalFileImportReceiptRecordDto receipt)
    {
        var unsealed = receipt with { EvidenceHash = null };
        return unsealed with
        {
            EvidenceHash = Sha256Digest.Compute(JsonSerializer.SerializeToUtf8Bytes(unsealed, JournalFileImportRegistryJsonContext.Default.JournalFileImportReceiptRecordDto))
        };
    }

    private static bool IsUnreadable(Exception ex) => ex is JsonException or InvalidDataException or IOException or UnauthorizedAccessException;

    private static string[] Files(string directory, string pattern) => Directory.Exists(directory) ? Directory.GetFiles(directory, pattern) : [];

    private static async Task<FileStream> AcquireLeaseAsync(string path, CancellationToken ct)
    {
        var deadline = DateTimeOffset.UtcNow.AddSeconds(30);
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                return new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            }
            catch (IOException) when (DateTimeOffset.UtcNow < deadline)
            {
                await Task.Delay(50, ct).ConfigureAwait(false);
            }
        }
    }

    // The prefix keeps an id such as "con" from being a reserved file name on Windows.
    private string ProfilePath(JournalFileImportScope scope, string profileId) => Path.Combine(ScopeRoot(scope), "profiles", $"p-{profileId}.json");

    private string ScopeRoot(JournalFileImportScope scope)
    {
        ArgumentNullException.ThrowIfNull(scope);
        ArgumentException.ThrowIfNullOrWhiteSpace(scope.FundProfileId);
        return Path.Combine(_root, Sha256Digest.ComputeUtf8(string.Join('\n', scope.TenantId?.Trim(), scope.CompanyId?.Trim(), scope.FundProfileId.Trim().ToLowerInvariant())));
    }
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, UseStringEnumConverter = true)]
[JsonSerializable(typeof(JournalFileImportProfileRecordDto[]))]
[JsonSerializable(typeof(JournalFileImportReceiptRecordDto))]
internal sealed partial class JournalFileImportRegistryJsonContext : JsonSerializerContext;

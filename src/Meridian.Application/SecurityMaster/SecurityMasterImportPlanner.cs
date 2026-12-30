using System.Text.Json;
using Meridian.Contracts.SecurityMaster;
using Meridian.Storage.SecurityMaster;

namespace Meridian.Application.SecurityMaster;

/// <summary>How a dry-run classifies one import row (review C4; validation and duplicates, review Priority 3).</summary>
public enum SecurityMasterImportRowDisposition
{
    /// <summary>No security claims any of the row's identifiers; importing creates one.</summary>
    Create,

    /// <summary>One security claims the row and its terms already match.</summary>
    Unchanged,

    /// <summary>One security claims the row and its terms differ; the diff needs a governed amendment.</summary>
    AmendProposal,

    /// <summary>
    /// The row's identifiers are claimed by more than one security, or by one that holds a different ISIN,
    /// CUSIP, SEDOL or FIGI; nothing is picked.
    /// </summary>
    Ambiguous,

    /// <summary>The row carries no usable identifier.</summary>
    Invalid,

    /// <summary>
    /// Creating the row would be refused: its terms fail the create's own checks or an Error-severity
    /// validation rule. <c>Issues</c> carries each code and message (review Priority 3).
    /// </summary>
    Refused,

    /// <summary>An earlier row of the same file already carries this row's primary identifier; it is skipped.</summary>
    Duplicate
}

/// <summary>One classified import row.</summary>
public sealed record SecurityMasterImportPlanRow(
    int RowIndex,
    string? PrimaryIdentifier,
    SecurityMasterImportRowDisposition Disposition,
    Guid? MatchedSecurityId,
    IReadOnlyList<Guid> CandidateSecurityIds,
    IReadOnlyList<string> ChangedFields,
    string? Message)
{
    /// <summary>One-based physical CSV line or JSON array ordinal. RowIndex retains its legacy compacted index.</summary>
    public int SourceRowNumber { get; init; }

    public bool BatchEligible => Disposition == SecurityMasterImportRowDisposition.Create && SecurityImportValidation.BatchEligible(Issues);

    /// <summary>
    /// The validation issues a create of this row would meet: the refusal for a <c>Refused</c> row,
    /// any warnings for a <c>Create</c> row. Empty when the planner has no create validator.
    /// </summary>
    public IReadOnlyList<SecurityValidationIssueDto> Issues { get; init; } = [];

    /// <summary>
    /// The governed creation draft staged for this <c>Create</c> row, or one an earlier run left open, when
    /// the plan was asked to stage drafts; null otherwise.
    /// </summary>
    public Guid? PendingRevisionId { get; init; }
}

/// <summary>A source row rejected before identity matching and governed draft staging.</summary>
public sealed record SecurityMasterImportParseRefusal(int SourceRowNumber, string Message);

/// <summary>The classified rows, source locations and parse issues from import planning.</summary>
public sealed record SecurityMasterImportPlan(
    IReadOnlyList<SecurityMasterImportPlanRow> Rows,
    IReadOnlyList<string> ParseErrors)
{
    /// <summary>Unit of SourceRowNumber: "csvLine" or "jsonItem" for a recognized format.</summary>
    public string? SourceRowKind { get; init; }

    public IReadOnlyList<SecurityMasterImportParseRefusal> ParseRefusals { get; init; } = [];

    public string? FileError { get; init; }

    public int Count(SecurityMasterImportRowDisposition disposition)
        => Rows.Count(row => row.Disposition == disposition);
}

/// <summary>
/// Review C4: match-first import planning. Each row resolves through the canonical identity claims
/// (provider is identity only for provider-scoped kinds) and is classified without writing anything.
/// A corrected file therefore shows its rows as amend proposals with the changed fields, instead of
/// the create-only import silently counting them as "skipped, already mastered".
/// </summary>
public sealed class SecurityMasterImportPlanner
{
    private readonly SecurityMasterCsvParser _csvParser;
    private readonly ISecurityMasterStore _store;
    private readonly ISecurityMasterCreateValidator? _createValidator;

    public SecurityMasterImportPlanner(
        SecurityMasterCsvParser csvParser,
        ISecurityMasterStore store,
        ISecurityMasterCreateValidator? createValidator = null)
    {
        _csvParser = csvParser ?? throw new ArgumentNullException(nameof(csvParser));
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _createValidator = createValidator;
    }

    public Task<SecurityMasterImportPlan> PlanAsync(string fileContent, string fileExtension, string actor, CancellationToken ct = default)
        => PlanAsync(fileContent, fileExtension, actor, stageDraft: null, ct);

    /// <summary>
    /// Plans the file. With <paramref name="stageDraft"/>, every row classified <c>Create</c> is also
    /// staged as a governed creation draft and carries its <c>PendingRevisionId</c>; a draft the staging
    /// refuses turns the row into <c>Refused</c>. Nothing else is written.
    /// </summary>
    public Task<SecurityMasterImportPlan> PlanAsync(
        string fileContent,
        string fileExtension,
        string actor,
        Func<CreateSecurityRequest, CancellationToken, Task<Guid>>? stageDraft,
        CancellationToken ct = default)
        => PlanCoreAsync(fileContent, fileExtension, actor, stageDraft is null
            ? null
            : async (row, _, token) => new SecurityMasterCreationResult(SecurityMasterCreationOutcome.DraftStaged, null)
            { RevisionId = await stageDraft(row, token).ConfigureAwait(false) }, ct);

    /// <summary>
    /// Plans the file and stages every <c>Create</c> row through <paramref name="run"/>, which knows every
    /// open and rejected draft. A row whose draft is still open keeps its <c>Create</c> disposition, carries
    /// that draft's id and says so; a row a reviewer rejected, or the staging refuses, becomes <c>Refused</c>.
    /// </summary>
    public Task<SecurityMasterImportPlan> PlanAsync(
        string fileContent,
        string fileExtension,
        string actor,
        SecurityMasterCreationRun run,
        SecurityMasterCreationProposal proposal,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(run);
        ArgumentNullException.ThrowIfNull(proposal);
        return PlanCoreAsync(fileContent, fileExtension, actor, (row, _, token) => run.StageAsync(row, proposal, token), ct);
    }

    internal Task<SecurityMasterImportPlan> PlanWithSourceAsync(
        string fileContent, string fileExtension, string actor,
        Func<CreateSecurityRequest, SecurityMasterImportPlanRow, CancellationToken, Task<Guid?>>? stageDraft,
        CancellationToken ct)
        => PlanCoreAsync(fileContent, fileExtension, actor, stageDraft is null
            ? null
            : async (request, row, token) => new SecurityMasterCreationResult(SecurityMasterCreationOutcome.DraftStaged, null)
            { RevisionId = await stageDraft(request, row, token).ConfigureAwait(false) }, ct);

    private async Task<SecurityMasterImportPlan> PlanCoreAsync(
        string fileContent,
        string fileExtension,
        string actor,
        Func<CreateSecurityRequest, SecurityMasterImportPlanRow, CancellationToken, Task<SecurityMasterCreationResult>>? stageDraft,
        CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(actor);
        var now = DateTimeOffset.UtcNow;
        var isCsv = SecurityMasterImportService.NormalizeFileExtension(fileExtension) == ".csv";
        IReadOnlyList<SecurityMasterImportSourceRow> sourceRows;
        try
        {
            sourceRows = SecurityMasterImportFileReader.ReadRows(_csvParser, fileContent, fileExtension, actor, now, ct);
        }
        catch (Exception ex) when (ex is FormatException or JsonException)
        {
            ct.ThrowIfCancellationRequested();
            return new SecurityMasterImportPlan([], ex is SecurityMasterPackageRefusal package ? package.Errors : [ex.Message]) { FileError = ex.Message };
        }

        var rows = new List<SecurityMasterImportPlanRow>(sourceRows.Count);
        var refusals = new List<SecurityMasterImportParseRefusal>();
        var session = new Session(this, isCsv, now);
        foreach (var source in sourceRows)
        {
            ct.ThrowIfCancellationRequested();
            if (source.Error is { } error)
            {
                refusals.Add(new(source.SourceRowNumber, error));
                continue;
            }

            rows.Add(await session.ClassifyAsync(rows.Count, source.SourceRowNumber, source.Request!, stageDraft, ct).ConfigureAwait(false));
        }

        return new SecurityMasterImportPlan(rows, refusals.Select(refusal => refusal.Message).ToArray())
        {
            SourceRowKind = isCsv ? "csvLine" : "jsonItem",
            ParseRefusals = refusals
        };
    }

    /// <summary>
    /// Starts a row-by-row classification of one file for the import itself, so an import and its plan
    /// answer from the same rules. Rows must be offered in file order.
    /// </summary>
    internal Session BeginFile(bool isCsv, DateTimeOffset asOf) => new(this, isCsv, asOf);

    /// <summary>
    /// Classifies one request against the mastered records, outside any file: what a provider feed needs
    /// to tell a security it already loaded from a new one.
    /// </summary>
    public Task<SecurityMasterImportPlanRow> ClassifyRequestAsync(CreateSecurityRequest request, DateTimeOffset asOf, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        return ClassifyAsync(0, request, asOf, ct);
    }

    /// <summary>One file's classification: the store lookups plus the identities earlier rows already hold.</summary>
    internal sealed class Session(SecurityMasterImportPlanner planner, bool isCsv, DateTimeOffset asOf)
    {
        private readonly Dictionary<(SecurityIdentifierKind Kind, string Value), int> _seenPrimaries = [];

        public async Task<SecurityMasterImportPlanRow> ClassifyAsync(
            int index,
            int sourceRowNumber,
            CreateSecurityRequest request,
            Func<CreateSecurityRequest, SecurityMasterImportPlanRow, CancellationToken, Task<SecurityMasterCreationResult>>? stageDraft,
            CancellationToken ct)
        {
            var primary = PrimaryOf(request);
            (SecurityIdentifierKind Kind, string Value)? key = primary is null || string.IsNullOrWhiteSpace(primary.Value)
                ? null
                : (primary.Kind, SecurityIdentifierNormalizer.NormalizeValue(primary.Kind, primary.Value));
            if (key.HasValue && _seenPrimaries.TryGetValue(key.Value, out var firstNumber))
            {
                return new(index, primary!.Value, SecurityMasterImportRowDisposition.Duplicate, null, [], [],
                    $"{(isCsv ? "CSV line" : "JSON item")} {firstNumber} already carries {primary.Kind} '{primary.Value}'; this row is skipped.")
                { SourceRowNumber = sourceRowNumber };
            }

            var row = await planner.ClassifyAsync(index, request, asOf, ct).ConfigureAwait(false);
            if (stageDraft is not null && row.Disposition == SecurityMasterImportRowDisposition.Create)
            {
                try
                {
                    var staged = await stageDraft(request, row with { SourceRowNumber = sourceRowNumber }, ct).ConfigureAwait(false);
                    row = staged.Outcome switch
                    {
                        SecurityMasterCreationOutcome.DraftStaged => row with { PendingRevisionId = staged.RevisionId },
                        SecurityMasterCreationOutcome.DraftPending => row with { PendingRevisionId = staged.RevisionId, Message = staged.Message },
                        _ => row with { Disposition = SecurityMasterImportRowDisposition.Refused, Message = staged.Message }
                    };
                }
                catch (ArgumentException refusal)
                {
                    row = row with { Disposition = SecurityMasterImportRowDisposition.Refused, Message = refusal.Message };
                }
            }

            // An unresolved row reserves no identity. A corrected row still needs its own decision.
            if (key is { } resolvedKey && row.Disposition is SecurityMasterImportRowDisposition.Create
                or SecurityMasterImportRowDisposition.Unchanged or SecurityMasterImportRowDisposition.AmendProposal)
            {
                _seenPrimaries[resolvedKey] = sourceRowNumber;
            }

            return row with { SourceRowNumber = sourceRowNumber };
        }
    }

    private static SecurityIdentifierDto? PrimaryOf(CreateSecurityRequest request)
        => request.Identifiers.FirstOrDefault(static identifier => identifier.IsPrimary) ?? request.Identifiers.FirstOrDefault();

    /// <summary>
    /// A row that would be created is validated as the create would validate it. An Error makes it
    /// <c>Refused</c>; warnings ride along on the <c>Create</c> row.
    /// </summary>
    private async Task<SecurityMasterImportPlanRow> ValidateCreateRowAsync(
        int index, CreateSecurityRequest request, SecurityIdentifierDto primary, CancellationToken ct)
    {
        if (_createValidator is null)
        {
            return new(index, primary.Value, SecurityMasterImportRowDisposition.Create, null, [], [], null);
        }

        var issues = await _createValidator.ValidateAsync(request, ct).ConfigureAwait(false);
        var blocking = issues
            .Where(static issue => issue.Severity is SecurityValidationSeverityDto.Error or SecurityValidationSeverityDto.Critical)
            .ToArray();
        return blocking.Length > 0
            ? new(index, primary.Value, SecurityMasterImportRowDisposition.Refused, null, [], [],
                string.Join("; ", blocking.Select(static issue => $"[{issue.Code}] {issue.Message}")))
            { Issues = issues }
            : new(index, primary.Value, SecurityMasterImportRowDisposition.Create, null, [], [], null) { Issues = issues };
    }

    private async Task<SecurityMasterImportPlanRow> ClassifyAsync(int index, CreateSecurityRequest request, DateTimeOffset asOf, CancellationToken ct)
    {
        // Compared as a create would store it, so a repeated "GBp" row does not differ from its GBX record.
        request = SecurityMasterService.WithStatedCurrency(request);
        var primary = PrimaryOf(request);
        if (primary is null || string.IsNullOrWhiteSpace(primary.Value))
        {
            return new(index, null, SecurityMasterImportRowDisposition.Invalid, null, [], [], "The row carries no identifier.");
        }

        var claims = new List<SecurityIdentityClaim>();
        foreach (var identifier in request.Identifiers.Where(static identifier => !string.IsNullOrWhiteSpace(identifier.Value)))
        {
            if (SecurityIdentifierNormalizer.IsExcludedFromAmbiguityPairing(identifier.Kind))
                continue;
            claims.AddRange(await SecurityIdentifierOwnership.FindOwnersAsync(_store, identifier, asOf, ct).ConfigureAwait(false));
        }

        var byId = request.SecurityId == Guid.Empty ? null : await _store.GetProjectionAsync(request.SecurityId, ct).ConfigureAwait(false);
        var candidateIds = claims.Select(static claim => claim.SecurityId).ToHashSet();
        if (byId is not null)
            candidateIds.Add(byId.SecurityId);
        var candidates = candidateIds.Order().ToArray();
        if (candidates.Length == 0)
        {
            if (await SecurityIdentifierOwnership.FindFormerPrimaryHolderAsync(_store, primary, asOf, ct).ConfigureAwait(false) is { } former)
            {
                return new(index, primary.Value, SecurityMasterImportRowDisposition.Refused, null, [former.SecurityId], [],
                    former.Describe(primary));
            }

            return await ValidateCreateRowAsync(index, request, primary, ct).ConfigureAwait(false);
        }

        if (candidates.Length > 1)
        {
            return new(index, primary.Value, SecurityMasterImportRowDisposition.Ambiguous, null, candidates, [],
                $"The row's identity resolves to {candidates.Length} securities; resolve the duplicate before importing.");
        }

        var existing = candidates[0] == request.SecurityId
            ? byId
            : await _store.GetProjectionAsync(candidates[0], ct).ConfigureAwait(false);
        if (existing is null)
        {
            const string message = "An identity claim exists but its security projection is unavailable. Resolve the claim before staging a creation.";
            return new(index, primary.Value, SecurityMasterImportRowDisposition.Refused, null, candidates, [], message)
            {
                Issues = [new(SecurityValidationSeverityDto.Error, "identity_projection_unavailable", "Identity projection unavailable",
                    message, ["identifiers"], "Inspect the receiving security and retry the import plan.", [])]
            };
        }

        // A row that names the security by id may correct any identifier. Any other row that shares a ticker
        // but states another ISIN, CUSIP, SEDOL or FIGI is another security, or a wrong ticker.
        if (existing.SecurityId != request.SecurityId
            && SecurityMasterFeedOwnerLookup.ContradictedIdentifier(request.Identifiers, existing.Identifiers) is { } contradicted)
        {
            return new(index, primary.Value, SecurityMasterImportRowDisposition.Ambiguous, null, candidates, [],
                $"Security '{existing.SecurityId:D}' ({existing.DisplayName}) shares an identifier with this row but holds a different {contradicted.Kind} than '{contradicted.Value}'. "
                + "Decide which of the two the row is; nothing was picked.");
        }

        var changed = new List<string>();
        if (!string.Equals(existing.AssetClass, SecurityAssetClassCatalog.Canonicalize(request.AssetClass), StringComparison.OrdinalIgnoreCase))
            changed.Add("assetClass");
        changed.AddRange(SecurityStatedTerms.Changed(existing.CommonTerms, existing.AssetSpecificTerms, request));

        var identities = ImportIdentifierComparison.Compare(request.Identifiers, existing.Identifiers, asOf);
        if (identities.Missing.Length > 0)
            changed.Add("identifiers");
        if (identities.PrimaryDiffers)
            changed.Add("identifiers.primary");

        return changed.Count == 0
            ? new(index, primary.Value, SecurityMasterImportRowDisposition.Unchanged, existing.SecurityId, candidates, [], null)
            : new(index, primary.Value, SecurityMasterImportRowDisposition.AmendProposal, existing.SecurityId, candidates, changed,
                $"Differs from the mastered record on {changed.Count} field(s); "
                + (existing.Status == SecurityStatusDto.Active
                    ? "stage a governed amendment to apply them."
                    : "the security is inactive and accepts no amendment, so check that the row should still be loaded."));
    }

    /// <summary>
    /// Fields the incoming document asserts with a value different from the stored one. A field the
    /// file omits is not a change (absence is incompleteness, not disagreement), and the envelope keys that
    /// describe the payload are ignored. With <paramref name="written"/>, the incoming document as a create
    /// would store it, a value that differs only in spelling is not a change either.
    /// </summary>
    internal static IEnumerable<string> DiffTopLevel(string prefix, JsonElement stored, JsonElement incoming, JsonElement written = default)
    {
        if (incoming.ValueKind != JsonValueKind.Object)
            yield break;

        foreach (var property in incoming.EnumerateObject())
        {
            if (property.Value.ValueKind == JsonValueKind.Null
                || SecurityTermsEnvelope.IsReservedKey(property.Name))
            {
                continue;
            }

            var storedValue = ValueOf(stored, property.Name);
            if (Same(storedValue, property.Value))
                continue;
            var writtenValue = ValueOf(written, property.Name);
            if (!SecurityAssetTermsSchema.IsPopulatedTermValue(writtenValue) || !Same(storedValue, writtenValue))
                yield return $"{prefix}.{property.Name}";
        }

        static JsonElement ValueOf(JsonElement document, string name)
            => document.ValueKind == JsonValueKind.Object
                ? document.EnumerateObject().FirstOrDefault(candidate => string.Equals(candidate.Name, name, StringComparison.OrdinalIgnoreCase)).Value
                : default;

        static bool Same(JsonElement left, JsonElement right)
            => left.ValueKind != JsonValueKind.Undefined
                && (JsonElement.DeepEquals(left, right)
                    || (left.ValueKind == JsonValueKind.Number && right.ValueKind == JsonValueKind.Number
                        && left.TryGetDecimal(out var one) && right.TryGetDecimal(out var other) && one == other));
    }
}

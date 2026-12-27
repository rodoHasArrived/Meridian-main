using System.Text.Json;
using System.Text.Json.Serialization;
using Meridian.Contracts.FundStructure;
using Meridian.Contracts.Integrity;

namespace Meridian.Contracts.Ledger;

/// <summary>Operator selection only. Rates, day counts, principal and amounts are always server-resolved.</summary>
public sealed record IntercompanyAccrualRequestDto(Guid SourceBookId, Guid InterestArrangementId,
    Guid PrincipalArrangementId, DateOnly AccrualFrom, DateOnly AccrualTo);

/// <summary>The digest proves the operator is drafting exactly the computation they previewed.</summary>
public sealed record CreateIntercompanyAccrualDraftRequest(IntercompanyAccrualRequestDto Accrual, string ExpectedEvidenceDigest);

/// <summary>A posted principal journal dated inside the accrual window, signed toward the outstanding balance.</summary>
public sealed record IntercompanyAccrualPrincipalMovementDto(Guid JournalEntryId, DateOnly EffectiveDate,
    [property: JsonNumberHandling(JsonNumberHandling.AllowReadingFromString | JsonNumberHandling.WriteAsString)] decimal SignedAmount);

/// <summary>Principal is read from posted journals of the reviewed loan profile; it is never typed in.</summary>
public sealed record IntercompanyAccrualPrincipalEvidenceDto(Guid PrincipalArrangementId, IntercompanyAccountRoleDto Role,
    IReadOnlyList<string> ReceivableAccountNodeIds, IReadOnlyList<string> PayableAccountNodeIds,
    [property: JsonNumberHandling(JsonNumberHandling.AllowReadingFromString | JsonNumberHandling.WriteAsString)] decimal OpeningPrincipal,
    int OpeningJournalCount, string OpeningJournalDigest, IReadOnlyList<IntercompanyAccrualPrincipalMovementDto> Movements);

/// <summary>
/// Everything that determined one accrual amount: the legal version and profile revision of every slice, the
/// principal journals, the calendars and kernel, and any governed FX conversion. Retained on the draft and
/// carried onto the posted journal; a client resave cannot replace it.
/// </summary>
public sealed record IntercompanyAccrualEvidenceDto(string RuleVersion, Guid DraftId, string TenantId,
    Guid SourceBookId, Guid SourceEntityId, Guid CounterpartyEntityId,
    Guid AccountingArrangementId, Guid PostingArrangementRevisionId,
    Guid AgreementId, int PostingAgreementVersion, string PostingAgreementPayloadHash,
    string TransactionId, DateOnly PostingDate, IntercompanyAccountRoleDto SourceRole,
    string MonetaryAccountNodeId, string OperatingAccountNodeId, string FunctionalCurrency,
    [property: JsonNumberHandling(JsonNumberHandling.AllowReadingFromString | JsonNumberHandling.WriteAsString)] decimal FunctionalAmount,
    IntercompanyAccrualPreviewDto Computation, IntercompanyAccrualPrincipalEvidenceDto Principal,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] ConsolidationFxAmountDto? Fx = null)
{
    /// <summary>Compounding loans (rule v3): the posted accrued-interest facts the base was read from. Absent otherwise.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IntercompanyAccrualCompoundingEvidenceDto? Compounding { get; init; }
}

/// <summary>
/// The posted accrued-interest balance of the loan-interest profile (same shape as principal evidence), the posted
/// accrual windows that prove every earlier day was accrued, and the first principal date coverage starts from.
/// </summary>
public sealed record IntercompanyAccrualCompoundingEvidenceDto(IntercompanyAccrualPrincipalEvidenceDto? AccruedInterest,
    IReadOnlyList<IntercompanyAccrualWindowDto> PostedWindows, DateOnly FirstPrincipalDate, DateOnly BalanceFrom);

/// <summary>Preview and draft share one shape so the operator reviews exactly what would be retained.</summary>
public sealed record IntercompanyAccrualProposalDto(IntercompanyAccrualPreviewDto Computation,
    IReadOnlyList<string> Diagnostics,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IntercompanyAccrualEvidenceDto? Evidence = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? EvidenceDigest = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] ManualJournalEntryDraftDto? Draft = null)
{
    [JsonIgnore] public bool IsReady => Computation.IsReady && Evidence is not null && Draft is not null;
}

/// <summary>Retained accrual provenance stays bound to the financial lines through review and posting.</summary>
public static class IntercompanyAccrualEvidenceGuard
{
    public const string EvidenceTag = "intercompany.accrualEvidence.v1";
    public const string DigestTag = "intercompany.accrualEvidence.sha256";
    public const string TransactionPrefix = "loan-interest:";

    /// <summary>Tag the workbench puts on a journal posted from a counterpart proposal draft.</summary>
    public const string CounterpartOriginTag = "intercompany.proposalId";

    /// <summary>A correction is a different journal and needs its own retry-stable posting identity.</summary>
    public static string CorrectionKey(Guid postedJournalEntryId, Guid correctionJournalEntryId)
        => $"intercompany-accrual-correction:{postedJournalEntryId:D}:{correctionJournalEntryId:D}";

    /// <summary>
    /// A recomputation after a reversal is a new economic event of the same window: its generation suffix keeps
    /// counterpart delivery from mistaking the reversed original's counterpart for an existing booking.
    /// </summary>
    public static string TransactionId(DateOnly accrualFrom, DateOnly accrualTo, int generation = 0)
        => TransactionPrefix + FormattableString.Invariant($"{accrualFrom:yyyyMMdd}-{accrualTo:yyyyMMdd}")
            + (generation == 0 ? string.Empty : FormattableString.Invariant($"#g{generation}"));

    /// <summary>Recovers the half-open accrual window a retained transaction identity declares.</summary>
    public static bool TryParseWindow(string? transactionId, out DateOnly accrualFrom, out DateOnly accrualTo)
    {
        accrualFrom = accrualTo = default;
        if (transactionId is null || !transactionId.StartsWith(TransactionPrefix, StringComparison.Ordinal))
            return false;
        var parts = transactionId[TransactionPrefix.Length..].Split('#')[0].Split('-');
        return parts.Length == 2
            && DateOnly.TryParseExact(parts[0], "yyyyMMdd", System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out accrualFrom)
            && DateOnly.TryParseExact(parts[1], "yyyyMMdd", System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out accrualTo)
            && accrualFrom < accrualTo;
    }

    public static IntercompanyAccrualEvidenceDto? Deserialize(string evidenceJson)
        => JsonSerializer.Deserialize(evidenceJson, IntercompanyAccrualJsonContext.Default.IntercompanyAccrualEvidenceDto);
    /// <summary>Canonical text of the principal facts, for comparing a rebuilt reading with the retained one.</summary>
    public static string Serialize(IntercompanyAccrualPrincipalEvidenceDto principal)
        => JsonSerializer.Serialize(principal, IntercompanyAccrualJsonContext.Default.IntercompanyAccrualPrincipalEvidenceDto);
    public static string Serialize(IntercompanyAccrualEvidenceDto evidence)
        => JsonSerializer.Serialize(evidence, IntercompanyAccrualJsonContext.Default.IntercompanyAccrualEvidenceDto);
    public static string Digest(string evidenceJson) => Sha256Digest.ComputeUtf8(evidenceJson);

    public static bool IsAccrualDraft(ManualJournalEntryDraftDto draft)
        => draft.IntercompanyAccrualEvidenceJson is not null || draft.IntercompanyAccrualEvidenceDigest is not null;

    /// <summary>
    /// True only for the draft the computation was retained for. A reversal or rebook clones the provenance
    /// under a new journal identity and is a correction, not a new accrual of the window.
    /// </summary>
    public static bool IsOriginalAccrualDraft(ManualJournalEntryDraftDto draft)
    {
        if (string.IsNullOrWhiteSpace(draft.IntercompanyAccrualEvidenceJson))
            return false;
        if (IntercompanyFeeAccrualEvidenceGuard.IsFeeEvidence(draft.IntercompanyAccrualEvidenceJson))
        {
            try
            { return IntercompanyFeeAccrualEvidenceGuard.Deserialize(draft.IntercompanyAccrualEvidenceJson)?.DraftId == draft.JournalEntryId; }
            catch (JsonException) { return false; }
        }
        try
        {
            return JsonSerializer.Deserialize(draft.IntercompanyAccrualEvidenceJson,
                IntercompanyAccrualJsonContext.Default.IntercompanyAccrualEvidenceDto)?.DraftId == draft.JournalEntryId;
        }
        catch (JsonException) { return false; }
    }

    private static bool NetsToZeroPerAccount(ManualJournalEntryDraftDto draft)
    {
        if (draft.Lines.Count == 0)
            return false;
        return draft.Lines
            .GroupBy(line => (line.AccountPath, line.Dimensions?.ChartAccountNodeId, line.Currency, TransactionCurrency: line.TransactionCurrency?.Currency))
            .All(group =>
                group.Sum(line => line.Side == AccountingTemplateLineSideDto.Debit ? line.Amount : -line.Amount) == 0m
                && group.Sum(line => line.TransactionCurrency is { } original
                    ? (line.Side == AccountingTemplateLineSideDto.Debit ? original.Amount : -original.Amount)
                    : 0m) == 0m);
    }

    /// <summary>Null when the draft still states exactly the retained computation; otherwise the refusal.</summary>
    public static string? Validate(ManualJournalEntryDraftDto draft)
    {
        ArgumentNullException.ThrowIfNull(draft);
        if (string.IsNullOrWhiteSpace(draft.IntercompanyAccrualEvidenceJson)
            || !Sha256Digest.IsCanonical(draft.IntercompanyAccrualEvidenceDigest)
            || !Sha256Digest.FixedEquals(draft.IntercompanyAccrualEvidenceDigest, Digest(draft.IntercompanyAccrualEvidenceJson)))
            return "Accrual provenance is missing or differs from the retained server computation.";
        // Fixed management fees share the accrual-evidence fields under their own rule and their own line checks.
        if (IntercompanyFeeAccrualEvidenceGuard.IsFeeEvidence(draft.IntercompanyAccrualEvidenceJson))
            return IntercompanyFeeAccrualEvidenceGuard.Validate(draft);
        IntercompanyAccrualEvidenceDto? evidence;
        try
        { evidence = JsonSerializer.Deserialize(draft.IntercompanyAccrualEvidenceJson, IntercompanyAccrualJsonContext.Default.IntercompanyAccrualEvidenceDto); }
        catch (JsonException) { return "Accrual provenance is invalid."; }
        if (evidence is null || !IntercompanyAccrualRules.IsSupported(evidence.RuleVersion)
            || evidence.Computation is not { IsReady: true, Amount: { } amount } || evidence.Principal is null
            || evidence.Computation.RuleVersion != evidence.RuleVersion)
            return "Accrual provenance uses an unsupported calculation rule.";
        // v3 always retains the compounding facts it read; v1 never compounds.
        if ((evidence.RuleVersion == IntercompanyAccrualRules.CompoundingRuleVersion) != (evidence.Compounding is not null)
            || evidence.Computation.Slices.Any(slice => slice.CompoundedInterest is not null)
                != (evidence.RuleVersion == IntercompanyAccrualRules.CompoundingRuleVersion))
            return "Accrual provenance states compounding that differs from its retained interest facts.";
        // v1 never carries a fixing; under v2 every pinned slice's rate is exactly its fixing plus the declared spread,
        // and under v4 its fixing held inside the pinned floor and cap plus the spread. v2 pins never carry a bound.
        var bounded = evidence.RuleVersion == IntercompanyAccrualRules.BoundedFloatingRuleVersion;
        if (evidence.Computation.Slices.Any(slice => slice.Fixing is { } pin
                ? !IntercompanyAccrualRules.IsFloating(evidence.RuleVersion)
                    || (!bounded && (pin.IndexFloor is not null || pin.IndexCap is not null))
                    || (pin.IndexFloor is { } floor && pin.IndexCap is { } cap && floor > cap)
                    || slice.AnnualRate != IntercompanyAccrualRules.AnnualRate(pin)
                : false)
            || (IntercompanyAccrualRules.IsFloating(evidence.RuleVersion) && evidence.Computation.Slices.All(slice => slice.Fixing is null))
            || (bounded && !evidence.Computation.Slices.Any(slice => slice.Fixing is { IndexFloor: not null } or { IndexCap: not null })))
            return "Accrual provenance states a floating rate that differs from its pinned fixing.";
        // A reversal or rebook of a posted accrual is a different journal; its inverse is proved by the
        // correction workflow against the immutable original, not by restating the original computation.
        // A rebook carries the posted accrual's inverse plus its replacement, so it must net to zero on
        // every account: an amount change is a reversal and a recomputation, never a rebook. Without
        // this, a rebook would recognize the window's interest again under trusted accrual evidence.
        if (evidence.DraftId != draft.JournalEntryId)
            return draft.RebookedFromJournalEntryId is not null && !NetsToZeroPerAccount(draft)
                ? "An accrual rebook restates the posted accrual exactly (its inverse plus an identical replacement); to change the amount, reverse it and recompute from the source facts."
                : null;
        if (evidence.SourceBookId != draft.LedgerBookId || evidence.PostingDate != draft.AccountingDate
            || !string.Equals(evidence.FunctionalCurrency, draft.Currency, StringComparison.Ordinal)
            || !string.Equals(evidence.TenantId, draft.TenantId, StringComparison.Ordinal))
            return "The accrual draft's book, date, currency or tenant differs from the retained computation.";
        if (draft.Lines.Count != 2 || draft.Lines[0].Side == draft.Lines[1].Side)
            return "An accrual draft carries exactly the computed debit and credit; edit the source facts and recompute instead.";
        // The lender debits its interest receivable; the borrower credits its interest payable. Swapping both
        // sides keeps the journal balanced and the amounts equal, so direction is bound explicitly.
        var monetarySide = evidence.SourceRole == IntercompanyAccountRoleDto.Receivable
            ? AccountingTemplateLineSideDto.Debit : AccountingTemplateLineSideDto.Credit;
        var monetary = draft.Lines.Where(line => line.Dimensions?.ChartAccountNodeId == evidence.MonetaryAccountNodeId).ToArray();
        var operating = draft.Lines.Where(line => line.Dimensions?.ChartAccountNodeId == evidence.OperatingAccountNodeId).ToArray();
        if (evidence.MonetaryAccountNodeId == evidence.OperatingAccountNodeId || monetary.Length != 1 || operating.Length != 1
            || monetary[0].Side != monetarySide || operating[0].Side == monetarySide)
            return "Accrual lines differ from the retained lending direction or accounts.";
        foreach (var line in draft.Lines)
        {
            var dimensions = line.Dimensions;
            var original = line.TransactionCurrency;
            if (line.Amount != evidence.FunctionalAmount || !string.Equals(line.Currency, evidence.FunctionalCurrency, StringComparison.Ordinal)
                || (original?.Amount ?? line.Amount) != amount
                || !string.Equals(original?.Currency ?? line.Currency, evidence.Computation.Currency, StringComparison.Ordinal)
                || dimensions is null || dimensions.IntercompanyAgreementId != evidence.AgreementId
                || dimensions.IntercompanyAgreementVersion != evidence.PostingAgreementVersion
                || dimensions.EntityId != evidence.SourceEntityId.ToString("D")
                || dimensions.CounterpartyId != evidence.CounterpartyEntityId.ToString("D")
                || (dimensions.AccountingArrangementId is { } arrangement
                    && (arrangement != evidence.AccountingArrangementId.ToString("D")
                        || dimensions.AccountingArrangementRevisionId != evidence.PostingArrangementRevisionId.ToString("D")
                        || dimensions.IntercompanyTransactionId != evidence.TransactionId)))
                return "Accrual lines differ from the retained amount, parties, agreement version or profile revision.";
        }
        return draft.Lines.Any(line => line.Dimensions?.AccountingArrangementId is not null) ? null
            : "An accrual draft requires its reviewed loan-interest profile attribution.";
    }
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    PropertyNameCaseInsensitive = true)]
[JsonSerializable(typeof(IntercompanyAccrualRequestDto))]
[JsonSerializable(typeof(CreateIntercompanyAccrualDraftRequest))]
[JsonSerializable(typeof(IntercompanyAccrualEvidenceDto))]
[JsonSerializable(typeof(IntercompanyAccrualPrincipalEvidenceDto))]
[JsonSerializable(typeof(IntercompanyAccrualCompoundingEvidenceDto))]
[JsonSerializable(typeof(IntercompanyAccrualProposalDto))]
[JsonSerializable(typeof(IntercompanyAccrualPreviewDto))]
public partial class IntercompanyAccrualJsonContext : JsonSerializerContext;

using System.Text.Json;
using System.Text.Json.Serialization;
using Meridian.Contracts.Ledger;
using Meridian.Contracts.Banking;
using Meridian.Contracts.Integrity;

namespace Meridian.Ledger;

/// <summary>Retains the exact call/commitment authority through draft review and posting.</summary>
public static class PrivateCapitalPostingAuthority
{
    public const string MetadataTag = "private-capital.authority";
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() }
    };

    public static string Serialize(PrivateCapitalPostingAuthorityDto authority)
        => JsonSerializer.Serialize(authority, JsonOptions);

    public static string BankTransactionHash(BankTransactionDto source)
    {
        // PostgreSQL numeric retains its storage scale and timestamps retain microseconds.
        // Hash economic values, not their incidental decimal scale or timezone rendering.
        var recordedAt = source.RecordedAt.ToUniversalTime();
        recordedAt = recordedAt.AddTicks(-(recordedAt.Ticks % 10));
        return Sha256Digest.ComputeUtf8(JsonSerializer.Serialize(new
        {
            source.BankTransactionId,
            source.EntityId,
            source.TransactionType,
            source.EffectiveDate,
            source.TransactionDate,
            source.SettlementDate,
            Amount = source.Amount.ToString("G29", System.Globalization.CultureInfo.InvariantCulture),
            source.Currency,
            source.ExternalRef,
            RecordedAt = recordedAt,
            source.IsVoided,
            source.RecordedBy,
            source.PendingPaymentId,
            source.EvidenceId,
            source.CanonicalInputHash
        }, JsonOptions));
    }

    public static bool MatchesBankTransaction(PrivateCapitalPostingAuthorityDto authority, BankTransactionDto source)
        => Guid.TryParse(authority.Scope.EntityId, out var entityId) && source.EntityId == entityId
           && Guid.TryParse(authority.BankLineId, out var sourceId) && source.BankTransactionId == sourceId
           && !source.IsVoided && source.Amount == authority.Amount && source.Amount > 0m
           && source.TransactionType == "CapitalCallFunding"
           && source.Currency == authority.Scope.Currency && source.EffectiveDate == authority.EffectiveDate
           && authority.BankTransactionHash == BankTransactionHash(source)
           // Statement evidence fixes the bank account the cash posts to. Neither side may leave it out.
           && authority.CashFinancialAccountId == StatementAccount(source);

    public const string DuplicateReceiptMessage =
        "This cash may already be recorded: a posted capital-call funding has the same amount and date but was evidenced another way, by an uploaded bank observation instead of a bank line or the reverse. Check that funding first. If this is a separate deposit, record it the same way as the first.";

    /// <summary>
    /// True when two bank records can describe one receipt. An uploaded observation and a statement line
    /// share no bank identity, so only entity, currency, amount and date can connect them. Records of the
    /// same kind keep their own identities and are never compared here.
    /// </summary>
    public static bool MayBeSameReceipt(BankTransactionDto first, BankTransactionDto second)
        => first.BankTransactionId != second.BankTransactionId && first.EntityId == second.EntityId
           && string.Equals(first.Currency, second.Currency, StringComparison.OrdinalIgnoreCase) && first.Amount == second.Amount
           && (StatementAccount(first) is null) != (StatementAccount(second) is null)
           && ReceiptDates(first).Intersect(ReceiptDates(second)).Any();

    // An observation can be dated earlier than it settles, and a bank may report either day.
    private static DateOnly[] ReceiptDates(BankTransactionDto source) => [source.TransactionDate, source.EffectiveDate, source.SettlementDate];

    /// <summary>True when posted funding already rests on other evidence of what may be the same cash.</summary>
    public static bool HasPossibleDuplicateReceipt(BankTransactionDto source, IEnumerable<PrivateCapitalPostingReceiptDto> receipts,
        IEnumerable<BankTransactionDto> bankTransactions)
    {
        var funded = receipts.Where(receipt => receipt.Kind == "Funding").Select(receipt => receipt.BankLineId).ToHashSet(StringComparer.Ordinal);
        return bankTransactions.Any(row => funded.Contains(row.BankTransactionId.ToString("D")) && MayBeSameReceipt(source, row));
    }

    /// <summary>The cash account a funding journal must debit: the evidenced bank account, or the fund's own cash.</summary>
    public static string CashAccountId(PrivateCapitalPostingAuthorityDto authority)
        => authority.CashFinancialAccountId?.ToString("D") ?? authority.Scope.FundProfileId;

    /// <summary>Identifies bank evidence taken from a statement line that an independent bank feed confirms.</summary>
    public const string StatementEvidenceKind = "bank-statement-movement-v1";

    /// <summary>The bank account named by statement evidence, or null for every other kind of evidence.</summary>
    public static Guid? StatementAccount(BankTransactionDto source)
    {
        if (source.ExternalRef is not { } text || !text.StartsWith('{'))
            return null;
        try
        {
            using var binding = JsonDocument.Parse(text);
            return binding.RootElement.TryGetProperty("kind", out var kind) && kind.ValueKind == JsonValueKind.String
                && kind.GetString() == StatementEvidenceKind
                // An unreadable account can never equal a retained one, so the evidence fails closed.
                ? binding.RootElement.TryGetProperty("financialAccountId", out var account) && account.ValueKind == JsonValueKind.String
                    && account.TryGetGuid(out var id) ? id : Guid.Empty
                : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    public static PrivateCapitalPostingAuthorityDto Deserialize(string json)
    {
        if (string.IsNullOrWhiteSpace(json) || json.Length > 32768)
            throw new InvalidOperationException("Approved capital-call authority is missing or exceeds its retention limit.");
        try
        {
            return JsonSerializer.Deserialize<PrivateCapitalPostingAuthorityDto>(json, JsonOptions)
                ?? throw new InvalidOperationException("Approved capital-call authority is unavailable.");
        }
        catch (JsonException exception)
        {
            throw new InvalidOperationException("Approved capital-call authority is invalid.", exception);
        }
    }

    public static bool IsCapitalCall(string? idempotencyKey, string? fundEventType)
        => string.Equals(fundEventType, "CapitalCall", StringComparison.OrdinalIgnoreCase)
           || idempotencyKey?.StartsWith("capital-call:", StringComparison.OrdinalIgnoreCase) == true
           || idempotencyKey?.StartsWith("capital-call-funding:", StringComparison.OrdinalIgnoreCase) == true;

    public static AutomatedJournalDraft Bind(
        AutomatedJournalDraft draft,
        PrivateCapitalPostingAuthorityDto authority,
        string investorId,
        string capitalAccountId)
    {
        var tags = new Dictionary<string, string>(draft.Metadata.Tags ?? new Dictionary<string, string>(), StringComparer.OrdinalIgnoreCase)
        {
            [MetadataTag] = Serialize(authority)
        };
        var lines = draft.Lines.Select(line =>
        {
            var dimensions = line.dimensions ?? new LedgerLineDimensionSet();
            var external = new Dictionary<string, string>(dimensions.ExternalGlDimensions, StringComparer.OrdinalIgnoreCase)
            {
                ["capitalCallId"] = authority.CallId,
                ["commitmentId"] = authority.CommitmentId,
                ["commitmentRevision"] = authority.CommitmentRevision.ToString(System.Globalization.CultureInfo.InvariantCulture),
                ["capitalActivityKind"] = authority.Kind == "Issuance" ? "CapitalCallIssuance" : "CapitalCallFunding"
            };
            return (line.account, line.debit, line.credit, (LedgerLineDimensionSet?)(dimensions with
            {
                EntityId = authority.Scope.EntityId,
                FundId = authority.Scope.FundProfileId,
                InvestorId = investorId,
                CapitalAccountId = capitalAccountId,
                ExternalGlDimensions = external
            }));
        }).ToArray();
        return draft with { Metadata = draft.Metadata with { Tags = tags }, Lines = lines };
    }

    public static string? ValidateDraft(ManualJournalEntryDraftDto draft)
    {
        if (draft.PrivateCapitalAuthorityJson is null)
            return "Capital-call issuance and funding require an approved retained commitment and call plan.";
        PrivateCapitalPostingAuthorityDto authority;
        try
        { authority = Deserialize(draft.PrivateCapitalAuthorityJson); }
        catch (InvalidOperationException exception) { return exception.Message; }
        var scope = authority.Scope;
        if (scope is null || !Same(scope.TenantId, draft.TenantId) || !Same(scope.CompanyId, draft.CompanyId)
            || !Same(scope.EntityId, draft.EntityId) || !Same(scope.FundProfileId, draft.FundProfileId)
            || scope.LedgerBookId != draft.LedgerBookId || !Same(scope.Currency, draft.Currency)
            || authority.EffectiveDate != draft.AccountingDate || authority.Amount <= 0m
            || draft.Lines.Count != 2 || draft.Lines.Any(line => line.Amount != authority.Amount
                || !Same(line.Currency, scope.Currency)))
            return "Capital-call draft no longer matches its retained scope, date or amount; recreate it from the call plan.";
        if (draft.Lines.Any(line => line.Dimensions is null || !Same(line.Dimensions.EntityId, scope.EntityId)
            || !Same(line.Dimensions.FundId, scope.FundProfileId)
            || !Same(line.Dimensions.InvestorId, draft.TreasuryContext?.InvestorId)
            || !Same(line.Dimensions.CapitalAccountId, draft.TreasuryContext?.CapitalAccountId)
            || !Same(line.Dimensions.ExternalGlDimensions.GetValueOrDefault("capitalCallId"), authority.CallId)
            || !Same(line.Dimensions.ExternalGlDimensions.GetValueOrDefault("commitmentId"), authority.CommitmentId)
            || line.Dimensions.ExternalGlDimensions.GetValueOrDefault("commitmentRevision") != authority.CommitmentRevision.ToString(System.Globalization.CultureInfo.InvariantCulture)
            || line.Dimensions.ExternalGlDimensions.GetValueOrDefault("capitalActivityKind") != (authority.Kind == "Issuance" ? "CapitalCallIssuance" : "CapitalCallFunding")))
            return "Capital-call draft dimensions no longer match the retained call authority.";
        if (authority.Kind is not ("Issuance" or "Funding")
            || authority.Kind == "Funding" && (string.IsNullOrWhiteSpace(authority.FundingReceiptId)
                || string.IsNullOrWhiteSpace(authority.BankLineId)))
            return "Capital-call funding requires stable receipt and retained bank-line identities.";
        return null;
    }

    internal static bool Same(string? first, string? second)
        => !string.IsNullOrWhiteSpace(first) && string.Equals(first.Trim(), second?.Trim(), StringComparison.OrdinalIgnoreCase);
}

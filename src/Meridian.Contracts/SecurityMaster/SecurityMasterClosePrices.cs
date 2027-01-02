using System.Text.Json;
using System.Text.Json.Serialization;
using Meridian.Contracts.Integrity;

namespace Meridian.Contracts.SecurityMaster;

/// <summary>A supported manual adjustment; the original selected source evidence remains retained.</summary>
public sealed record SecurityClosePriceOverrideDto(decimal Price, SecurityPriceUnit Unit, string Rationale, string EvidenceReference);
public sealed record SecurityClosePriceInputDto(Guid SecurityId, SecurityClosePriceOverrideDto? Override = null);

/// <summary>The date uses UTC; account and book identities are exact, case-sensitive scopes.
/// Retain RequestId across retries to recover the same immutable capture after a lost response.</summary>
public sealed record CreateSecurityClosePriceSetRequest(
    string AccountId, string BookId, DateOnly ValuationDate, DateTimeOffset EvaluatedAsOf,
    IReadOnlyList<SecurityClosePriceInputDto> Securities, decimal MaxSourceDispersionPercent,
    string CreatedBy, Guid? CorrectsSnapshotId = null, string? CorrectionRationale = null,
    DateTimeOffset? KnowledgeAsOf = null, Guid? RequestId = null);

public sealed record ApproveSecurityClosePriceSetRequest(
    string AccountId, string BookId, DateOnly ValuationDate, Guid SnapshotId, string Reviewer, string Rationale);

public sealed record SecurityClosePriceLineDto(
    Guid SecurityId, SecurityPriceGoldenCopyDto? Selection, IReadOnlyList<SecurityRawPriceDto> Observations,
    SecurityClosePriceOverrideDto? Override, decimal? ClosePrice, SecurityPriceUnit Unit)
{
    /// <summary>
    /// The security's own currency at the evaluation cutoff, which quote currencies are read against.
    /// Null on lines retained before it was captured; those keep the rules they were assessed with.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? SecurityCurrency { get; init; }
}
public sealed record SecurityClosePriceBlockerDto(Guid SecurityId, string Code, string Reason);

/// <summary>An immutable review input. Corrections append a contiguous linked version.</summary>
public sealed record SecurityClosePriceSnapshotDto(
    Guid SnapshotId, string AccountId, string BookId, DateOnly ValuationDate, int Version,
    Guid? CorrectsSnapshotId, string? CorrectionRationale, DateTimeOffset EvaluatedAsOf,
    DateTimeOffset KnowledgeAsOf, decimal MaxSourceDispersionPercent, string CreatedBy,
    DateTimeOffset CreatedAt, IReadOnlyList<SecurityClosePriceLineDto> Lines,
    IReadOnlyList<SecurityClosePriceBlockerDto> Blockers,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? CreationCommandDigest = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] DateTimeOffset? RequestedKnowledgeAsOf = null);

/// <summary>Independent review bound to the exact immutable snapshot digest.</summary>
public sealed record SecurityClosePriceApprovalDto(
    Guid SnapshotId, string SnapshotSha256, string Reviewer, string Rationale, DateTimeOffset ApprovedAt);
public sealed record SecurityClosePriceSetDto(SecurityClosePriceSnapshotDto Snapshot, SecurityClosePriceApprovalDto? Approval);

/// <summary>Shared fail-closed evidence rules used at both application and durable write boundaries.</summary>
public static class SecurityClosePriceEvidence
{
    public static string Digest(SecurityClosePriceSnapshotDto snapshot)
        => Sha256Digest.ComputeUtf8(JsonSerializer.Serialize(snapshot, SecurityMasterClosePricesJsonContext.Default.SecurityClosePriceSnapshotDto));

    /// <summary>Identifies the normalized command without generated timestamps, receipts or live observations.</summary>
    public static string CreationCommandDigest(CreateSecurityClosePriceSetRequest request)
    {
        var normalized = request with
        {
            AccountId = request.AccountId.Trim(),
            BookId = request.BookId.Trim(),
            CreatedBy = request.CreatedBy.Trim(),
            CorrectionRationale = request.CorrectionRationale?.Trim(),
            EvaluatedAsOf = request.EvaluatedAsOf.ToUniversalTime(),
            KnowledgeAsOf = request.KnowledgeAsOf?.ToUniversalTime(),
            Securities = request.Securities.OrderBy(input => input.SecurityId).ToArray()
        };
        return Sha256Digest.ComputeUtf8(JsonSerializer.Serialize(normalized,
            SecurityMasterClosePricesJsonContext.Default.CreateSecurityClosePriceSetRequest));
    }

    public static IReadOnlyList<SecurityClosePriceBlockerDto> Assess(
        IReadOnlyList<SecurityClosePriceLineDto> lines, decimal maxDispersionPercent)
    {
        var blockers = new List<SecurityClosePriceBlockerDto>();
        foreach (var line in lines)
        {
            void Block(string code, string reason) => blockers.Add(new(line.SecurityId, code, reason));
            if (line.Selection is not { } selected)
            {
                Block("UnsupportedPrice", "No supported retained source selection exists for this security and account.");
                continue;
            }
            // The comparison list omits tied, conflicting observations. V2 retains
            // them in the source evidence and applies all close checks to both
            // views. Keep the exact observation list and blockers of v1 receipts.
            var observations = line.Observations;
            var invalidQuotation = false;
            if (selected.QualityEvidence is { PolicyVersion: >= 2 } evidence)
            {
                var sources = evidence.Sources;
                if (sources is not null)
                    observations = observations.Union(sources.Select(s => s?.Observation).OfType<SecurityRawPriceDto>()).ToArray();
                invalidQuotation = sources is not { Count: > 0 }
                    || sources.Any(s => s is null || (s.Observation is null && s.Reason != "Missing"))
                    || !SecurityPriceQuotationEvidence.IsValidFor(selected.Unit, selected.Quotation)
                    || observations.Any(p => !SecurityPriceQuotationEvidence.IsValidFor(p.Unit, p.Quotation));
            }
            if (selected.IsStaleFallback)
                Block("StalePrice", $"Selected source {selected.SelectedSource} is {selected.DaysStale} days old and exceeds its hierarchy limit.");
            if (selected.GoldenCopyPrice <= 0 || observations.Any(p => p.Price <= 0))
                Block("UnsupportedPrice", "Retained source observations must contain positive supported prices; an override cannot repair unsupported source evidence.");
            if (line.ClosePrice is null or <= 0 || line.Unit == SecurityPriceUnit.Unspecified || !Enum.IsDefined(line.Unit))
                Block("UnsupportedPrice", "A positive close price with an explicit supported quote unit is required.");
            if (observations.Any(p => p.Unit != line.Unit || p.Unit == SecurityPriceUnit.Unspecified || !Enum.IsDefined(p.Unit)))
                Block("IncomparableUnits", "Retained source observations have unsupported or different quote units; no undeclared conversion is permitted.");
            if (invalidQuotation)
                Block("InvalidQuotation", "Correct incomplete quotation or settlement evidence before approving a close.");
            if (observations.Any(p => !SecurityPriceQuotationEvidence.EconomicallyComparable(p.Quotation, selected.Quotation)))
                Block("IncomparableQuotationBasis", "Retained observations differ in clean/dirty quotation or settlement basis; normalize and review before close approval.");
            // Pence against pounds is exact, so one old pence price from any source does not block a close in pounds.
            (string? Currency, decimal Price) Comparable(decimal price, SecurityPriceUnit unit, string? quoteCurrency)
                => line.SecurityCurrency is { } own && SecurityPriceCurrency.Express(price, unit, quoteCurrency, own) is { Price: { } expressed }
                    ? (own, expressed) : (quoteCurrency ?? line.SecurityCurrency, price);
            if (observations.Any(p => Comparable(p.Price, p.Unit, p.QuoteCurrency).Currency
                != Comparable(selected.GoldenCopyPrice, selected.Unit, selected.QuoteCurrency).Currency))
                Block("IncomparableQuoteCurrency", line.SecurityCurrency is null
                    ? "Retained observations state different quote currencies, or only some state one; no conversion is applied."
                    : $"Retained observations are in different quote currencies; no conversion is applied. A source that states none is read as {line.SecurityCurrency}.");
            if (selected.QuoteCurrency == ProviderCurrencyCodes.PenceSterling && line.SecurityCurrency is null or "GBP")
                Block("MinorUnitPrice", "The selected price is in pence (GBX). A close price is read in the major currency; record the source price in GBP.");
            else if (line.SecurityCurrency is { } currency && SecurityPriceCurrency.Differs(selected.QuoteCurrency, currency))
                Block(SecurityPriceCurrency.MismatchCode, $"The selected price is quoted in {selected.QuoteCurrency} and the security is in {currency}. No FX conversion is applied; record a source price in {currency}.");
            if (line.Override is { } manual && (string.IsNullOrWhiteSpace(manual.Rationale)
                || string.IsNullOrWhiteSpace(manual.EvidenceReference) || manual.Unit != selected.Unit))
                Block("UnsupportedOverride", "An override requires rationale, supporting evidence and the selected source's quote unit.");
            if (line.ClosePrice is > 0 && !invalidQuotation)
            {
                var close = Comparable(line.ClosePrice.Value, line.Unit, selected.QuoteCurrency).Price;
                var comparable = observations.Where(p => p.Unit == line.Unit).Select(p => Comparable(p.Price, p.Unit, p.QuoteCurrency).Price)
                    .Append(close).ToArray();
                try
                {
                    var dispersion = (comparable.Max() - comparable.Min()) / close * 100m;
                    if (dispersion > maxDispersionPercent)
                        Block("SourceDispersion", FormattableString.Invariant($"Source dispersion {dispersion:0.####}% exceeds the retained {maxDispersionPercent:0.####}% limit."));
                }
                catch (ArithmeticException)
                {
                    Block("SourceDispersion", "Source dispersion exceeds the supported decimal range; exact source observations remain retained and require correction.");
                }
            }
        }
        return blockers;
    }

    public static void Validate(SecurityClosePriceSnapshotDto snapshot)
    {
        if (snapshot.SnapshotId == Guid.Empty || string.IsNullOrWhiteSpace(snapshot.AccountId)
            || snapshot.AccountId != snapshot.AccountId.Trim() || string.IsNullOrWhiteSpace(snapshot.BookId)
            || snapshot.BookId != snapshot.BookId.Trim() || snapshot.ValuationDate == default
            || System.Text.Encoding.UTF8.GetByteCount(snapshot.AccountId) > 256 || System.Text.Encoding.UTF8.GetByteCount(snapshot.BookId) > 256
            || snapshot.Version < 1 || snapshot.EvaluatedAsOf == default || snapshot.KnowledgeAsOf == default
            || DateOnly.FromDateTime(snapshot.EvaluatedAsOf.UtcDateTime) != snapshot.ValuationDate
            || snapshot.CreatedAt == default || string.IsNullOrWhiteSpace(snapshot.CreatedBy)
            || snapshot.EvaluatedAsOf > snapshot.CreatedAt || snapshot.KnowledgeAsOf > snapshot.CreatedAt
            || snapshot.CreatedBy != snapshot.CreatedBy.Trim() || snapshot.MaxSourceDispersionPercent < 0
            || (snapshot.Version == 1) != (snapshot.CorrectsSnapshotId is null)
            || snapshot.CorrectsSnapshotId == Guid.Empty || snapshot.CorrectsSnapshotId == snapshot.SnapshotId
            || (snapshot.CorrectsSnapshotId is not null && string.IsNullOrWhiteSpace(snapshot.CorrectionRationale))
            || snapshot.Lines.Count == 0 || snapshot.Lines.Any(l => l.SecurityId == Guid.Empty)
            || snapshot.Lines.Select(l => l.SecurityId).Distinct().Count() != snapshot.Lines.Count)
            throw new ArgumentException("A close snapshot requires exact account/book/date scope, distinct securities, actor, cutoffs and valid correction lineage.");
        if (snapshot.CreationCommandDigest is { } commandDigest)
        {
            var command = new CreateSecurityClosePriceSetRequest(snapshot.AccountId, snapshot.BookId, snapshot.ValuationDate,
                snapshot.EvaluatedAsOf, snapshot.Lines.Select(line => new SecurityClosePriceInputDto(line.SecurityId, line.Override)).ToArray(),
                snapshot.MaxSourceDispersionPercent, snapshot.CreatedBy, snapshot.CorrectsSnapshotId, snapshot.CorrectionRationale,
                snapshot.RequestedKnowledgeAsOf, snapshot.SnapshotId);
            if (!Sha256Digest.IsCanonical(commandDigest)
                || snapshot.KnowledgeAsOf != (snapshot.RequestedKnowledgeAsOf ?? snapshot.CreatedAt)
                || !Sha256Digest.FixedEquals(commandDigest, CreationCommandDigest(command)))
                throw new ArgumentException("The retained creation command digest must match this exact immutable snapshot and requested knowledge cutoff.");
        }
        else if (snapshot.RequestedKnowledgeAsOf is not null)
            throw new ArgumentException("A requested knowledge cutoff requires the retained creation command digest.");
        foreach (var line in snapshot.Lines)
        {
            if (line.SecurityCurrency is { } currency && currency != ProviderCurrencyCodes.Canonicalize(currency))
                throw new ArgumentException("A close line must retain the security's currency as its canonical code.");
            if (line.Selection is { } selection)
            {
                if (selection.SecurityId != line.SecurityId || selection.SelectionReceiptId is null)
                    throw new ArgumentException("A close line must reference its retained security selection.");
                if (selection.SelectionReceiptId == Guid.Empty || selection.EvaluatedAsOf != snapshot.EvaluatedAsOf
                    || selection.KnowledgeAsOf != snapshot.KnowledgeAsOf
                    || selection.HierarchySnapshot is not { } hierarchy || hierarchy.SecurityId != line.SecurityId
                    || hierarchy.AccountId?.Trim() != snapshot.AccountId
                    || line.ClosePrice != (line.Override?.Price ?? selection.GoldenCopyPrice)
                    || line.Unit != (line.Override?.Unit ?? selection.Unit))
                    throw new ArgumentException("Close selection evidence, units and final price must agree with the retained scope and cutoffs.");
                var observations = new[] { new SecurityRawPriceDto(selection.SelectedSource, selection.GoldenCopyPrice, selection.PriceAsOf, selection.Unit) { Quotation = selection.Quotation, QuoteCurrency = selection.QuoteCurrency } }
                    .Concat(selection.ComparisonPrices.Select(p => new SecurityRawPriceDto(p.SourceId, p.Price, p.PriceAsOf, p.Unit) { Quotation = p.Quotation, QuoteCurrency = p.QuoteCurrency }))
                    .OrderBy(p => p.SourceId, StringComparer.Ordinal).ToArray();
                if (!observations.SequenceEqual(line.Observations))
                    throw new ArgumentException("Close observations must retain the exact selection and comparison source rows.");
            }
            else if (line.ClosePrice is not null || line.Unit != SecurityPriceUnit.Unspecified)
                throw new ArgumentException("Unsupported source inputs cannot supply a certifiable close price.");
        }
        if (!Assess(snapshot.Lines, snapshot.MaxSourceDispersionPercent).SequenceEqual(snapshot.Blockers))
            throw new ArgumentException("Close snapshot blockers must agree with retained source evidence.");
    }

    public static void ValidateApproval(SecurityClosePriceSnapshotDto snapshot, SecurityClosePriceApprovalDto approval)
    {
        Validate(snapshot);
        if (snapshot.Blockers.Count > 0 || approval.SnapshotId != snapshot.SnapshotId
            || !Sha256Digest.FixedEquals(approval.SnapshotSha256, Digest(snapshot))
            || string.IsNullOrWhiteSpace(approval.Reviewer) || approval.Reviewer != approval.Reviewer.Trim()
            || string.Equals(approval.Reviewer, snapshot.CreatedBy, StringComparison.OrdinalIgnoreCase)
            || string.IsNullOrWhiteSpace(approval.Rationale) || approval.ApprovedAt < snapshot.CreatedAt)
            throw new InvalidOperationException("Close approval requires an independent reviewer, rationale, matching immutable evidence and no unresolved blockers.");
    }
}

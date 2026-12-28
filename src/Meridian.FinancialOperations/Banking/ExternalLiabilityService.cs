using System.Text.Json;
using Meridian.Contracts.Banking;
using Meridian.Contracts.PrivateCapital;
using Meridian.Contracts.SecurityMaster;
using Meridian.Core.ReferenceData;
using Meridian.Storage.FundAccounts;

namespace Meridian.FinancialOperations.Banking;

/// <summary>
/// Retains what is owed to lenders outside the broker, as dated observations. It posts no journal,
/// moves no cash, and never presents an undrawn limit as money available.
/// </summary>
/// <remarks>
/// Observations are appended to the tenant and company partition of <see cref="IPrivateCapitalRecordStore"/>,
/// which serializes writers, never replaces a row, and is durable on PostgreSQL and on local files.
/// A correction is a new observation that names the one it supersedes.
/// </remarks>
public sealed partial class ExternalLiabilityService(IPrivateCapitalRecordStore store, TimeProvider? timeProvider = null)
{
    internal const string RecordKind = "external-liability-observation";
    private const int MaximumNameLength = 200;
    private const int MaximumTextLength = 1_000;
    private const decimal MaximumRatePercent = 1_000m;
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private readonly TimeProvider _time = timeProvider ?? TimeProvider.System;

    /// <summary>
    /// Records one observation. Repeating an observation id with the same content returns the
    /// retained observation; repeating it with different content is refused.
    /// </summary>
    public async Task<ExternalLiabilityObservationDto> RecordAsync(
        PrivateCapitalScope scope,
        string fundProfileId,
        RecordExternalLiabilityRequest request,
        string recordedBy,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(recordedBy);
        var candidate = Normalize(fundProfileId, request, recordedBy.Trim());
        ExternalLiabilityObservationDto? result = null;
        await store.AppendAsync(scope, records =>
        {
            var retained = Decode(records);
            if (retained.FirstOrDefault(item => item.ObservationId == candidate.ObservationId) is { } existing)
            {
                // A new facility gets its id from the server, so a replay adopts the retained one.
                var replay = candidate with
                {
                    FacilityId = request.FacilityId ?? existing.FacilityId,
                    RecordedAt = existing.RecordedAt,
                    RecordedBy = existing.RecordedBy
                };
                if (replay != existing)
                    throw new BankingConflictException($"Observation '{candidate.ObservationId}' is already recorded with different content.");
                result = existing;
                return [];
            }

            RequireConsistentFacility(retained, candidate, isExistingFacility: request.FacilityId is not null);
            result = candidate;
            return [new PrivateCapitalStoredRecord(RecordKind, candidate.ObservationId, JsonSerializer.Serialize(candidate, Json))];
        }, ct).ConfigureAwait(false);
        return result!;
    }

    /// <summary>Each facility's latest uncorrected observation with its full history.</summary>
    public async Task<ExternalLiabilityListDto> ListAsync(PrivateCapitalScope scope, string fundProfileId, CancellationToken ct = default)
    {
        var retained = Decode(await store.ReadAsync(scope, ct).ConfigureAwait(false))
            .Where(item => string.Equals(item.FundProfileId, fundProfileId, StringComparison.OrdinalIgnoreCase))
            .ToArray();
        var facilities = retained
            .GroupBy(static item => item.FacilityId)
            .Select(static group =>
            {
                var corrections = group.Where(static item => item.SupersedesObservationId is not null)
                    .ToDictionary(static item => item.SupersedesObservationId!.Value, static item => item.ObservationId);
                var history = group
                    .Select(item => item with
                    {
                        SupersededByObservationId = corrections.TryGetValue(item.ObservationId, out var by) ? by : null
                    })
                    .OrderByDescending(static item => item.AsOfDate)
                    .ThenByDescending(static item => item.RecordedAt)
                    .ToArray();
                return new ExternalLiabilityFacilityDto(
                    group.Key,
                    history.First(static item => item.SupersededByObservationId is null),
                    history);
            })
            .OrderBy(static facility => facility.Current.LenderName, StringComparer.OrdinalIgnoreCase)
            .ThenBy(static facility => facility.FacilityId)
            .ToArray();
        return new ExternalLiabilityListDto(fundProfileId, _time.GetUtcNow(), facilities);
    }

    /// <summary>Totals the current observations per currency. An unknown amount is counted, never treated as zero.</summary>
    public static IReadOnlyList<ExternalLiabilityCurrencyTotalDto> TotalByCurrency(IReadOnlyList<ExternalLiabilityFacilityDto> facilities)
    {
        ArgumentNullException.ThrowIfNull(facilities);
        return facilities
            .Select(static facility => facility.Current)
            .GroupBy(static current => current.Currency, StringComparer.Ordinal)
            .OrderBy(static group => group.Key, StringComparer.Ordinal)
            .Select(static group => new ExternalLiabilityCurrencyTotalDto(
                group.Key,
                group.Count(),
                SumKnown(group.Select(static item => item.PrincipalOutstanding)),
                group.Count(static item => item.PrincipalOutstanding is null),
                SumKnown(group.Select(static item => item.AccruedInterest)),
                group.Count(static item => item.AccruedInterest is null),
                group.Min(static item => item.AsOfDate),
                group.Max(static item => item.AsOfDate)))
            .ToArray();
    }

    private static decimal? SumKnown(IEnumerable<decimal?> amounts) =>
        TreasuryAmount.SumExact(amounts.OfType<decimal>());

    private static ExternalLiabilityObservationDto[] Decode(IReadOnlyList<PrivateCapitalStoredRecord> records)
        => records.Where(static record => record.Kind == RecordKind)
            .Select(static record => JsonSerializer.Deserialize<ExternalLiabilityObservationDto>(record.Payload, Json)
                ?? throw new InvalidDataException("A retained external liability could not be read."))
            .ToArray();

    private static void RequireConsistentFacility(
        IReadOnlyList<ExternalLiabilityObservationDto> retained,
        ExternalLiabilityObservationDto candidate,
        bool isExistingFacility)
    {
        var facility = retained.Where(item => item.FacilityId == candidate.FacilityId).ToArray();
        // A facility of another fund is reported exactly like one that does not exist.
        if (isExistingFacility && (facility.Length == 0
            || facility.Any(item => !string.Equals(item.FundProfileId, candidate.FundProfileId, StringComparison.OrdinalIgnoreCase))))
        {
            throw new BankingException("The facility was not found for this fund.");
        }

        if (candidate.SupersedesObservationId is { } supersededId)
        {
            if (facility.All(item => item.ObservationId != supersededId))
                throw new BankingException("A correction must name an observation of the same facility.");
            if (facility.Any(item => item.SupersedesObservationId == supersededId))
                throw new BankingConflictException("That observation has already been corrected. Correct the newer one instead.");
        }

        var corrected = facility.Where(static item => item.SupersedesObservationId is not null)
            .Select(static item => item.SupersedesObservationId!.Value)
            .Append(candidate.SupersedesObservationId ?? Guid.Empty)
            .ToHashSet();
        var current = facility.Where(item => !corrected.Contains(item.ObservationId))
            .OrderByDescending(item => item.AsOfDate).ThenByDescending(item => item.RecordedAt).FirstOrDefault();
        if (candidate.SupersedesObservationId is null && current is not null &&
            (current.FacilityKind != candidate.FacilityKind ||
                !string.Equals(current.LenderName, candidate.LenderName, StringComparison.OrdinalIgnoreCase)))
            throw new BankingException("The lender or facility kind changed. Correct the original observation explicitly or start a new facility.");
        if (facility.Any(item => !corrected.Contains(item.ObservationId) && item.Currency != candidate.Currency))
            throw new BankingException("A facility is owed in one currency. Record another currency as a separate facility.");
    }

    private ExternalLiabilityObservationDto Normalize(string fundProfileId, RecordExternalLiabilityRequest request, string recordedBy)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentException.ThrowIfNullOrWhiteSpace(fundProfileId);
        if (!Enum.IsDefined(request.FacilityKind))
            throw new BankingException("A facility kind is required.");
        if (!Enum.IsDefined(request.Source))
            throw new BankingException("The source must be Manual or Statement.");
        if (request.RateBasis is { } basis && !Enum.IsDefined(basis))
            throw new BankingException("The rate basis must be Fixed or Floating.");
        if (!ProviderCurrencyCodes.TryNormalizeMajorUnit(request.Currency, out var stated, out _) ||
            !CurrencyCodeCatalog.TryNormalizeCurrent(stated, out var currency))
            throw new BankingException("Currency must be a current three-letter currency code.");
        // One day of tolerance: the lender's date can be ahead of UTC.
        if (request.AsOfDate == default || request.AsOfDate > DateOnly.FromDateTime(_time.GetUtcNow().UtcDateTime).AddDays(1))
            throw new BankingException("The as-of date is required and cannot be in the future.");
        if (request.FacilityId == Guid.Empty || request.ObservationId == Guid.Empty || request.SupersedesObservationId == Guid.Empty)
            throw new BankingException("Facility and observation ids cannot be empty.");
        if (request.SupersedesObservationId is not null && request.FacilityId is null)
            throw new BankingException("A correction must name the facility it corrects.");

        RequireNotNegative(request.PrincipalOutstanding, "Principal outstanding");
        RequireNotNegative(request.CommittedLimit, "Committed limit");
        RequireNotNegative(request.AccruedInterest, "Accrued interest");
        RequireNotNegative(request.CollateralValue, "Collateral value");
        var index = Text(request.FloatingIndex, "Floating index", MaximumNameLength);
        if (request.FixedRatePercent is not null && request.RateBasis != ExternalRateBasis.Fixed)
            throw new BankingException("A fixed rate needs a fixed rate basis.");
        if ((index is not null || request.SpreadPercent is not null) && request.RateBasis != ExternalRateBasis.Floating)
            throw new BankingException("An index or spread needs a floating rate basis.");
        if (Math.Abs(request.FixedRatePercent ?? 0m) > MaximumRatePercent || Math.Abs(request.SpreadPercent ?? 0m) > MaximumRatePercent)
            throw new BankingException($"Rates are annual percentages and cannot exceed {MaximumRatePercent}.");

        if (request.NextRateResetDate is { } reset && (request.RateBasis != ExternalRateBasis.Floating ||
            reset < request.AsOfDate || reset > request.MaturityDate))
            throw new BankingException("A next reset needs a floating rate and must fall between the observation and maturity.");

        var evidence = Text(request.EvidenceReference, "Evidence reference", MaximumTextLength);
        if (request.Source == ExternalLiabilitySource.Statement && evidence is null)
            throw new BankingException("A statement observation needs its evidence reference.");
        var note = Text(request.Note, "Note", MaximumTextLength);
        if (request.SupersedesObservationId is not null && note is null)
            throw new BankingException("A correction needs a note saying what was wrong.");

        return new ExternalLiabilityObservationDto(
            request.ObservationId ?? Guid.NewGuid(),
            request.FacilityId ?? Guid.NewGuid(),
            fundProfileId.Trim(),
            Text(request.LenderName, "Lender name", MaximumNameLength) ?? throw new BankingException("The lender name is required."),
            request.FacilityKind,
            currency,
            request.AsOfDate,
            request.PrincipalOutstanding,
            request.CommittedLimit,
            request.RateBasis,
            request.FixedRatePercent,
            index,
            request.SpreadPercent,
            request.MaturityDate,
            request.AccruedInterest,
            Text(request.CollateralDescription, "Collateral description", MaximumTextLength),
            request.CollateralValue,
            request.Source,
            evidence,
            note,
            recordedBy,
            _time.GetUtcNow(),
            request.SupersedesObservationId, NextRateResetDate: request.NextRateResetDate);
    }

    private static void RequireNotNegative(decimal? amount, string field)
    {
        if (amount < 0m)
            throw new BankingException($"{field} cannot be negative.");
    }

    private static string? Text(string? value, string field, int maximumLength)
    {
        var trimmed = value?.Trim();
        if (string.IsNullOrEmpty(trimmed))
            return null;
        return trimmed.Length <= maximumLength
            ? trimmed
            : throw new BankingException($"{field} cannot exceed {maximumLength} characters.");
    }
}

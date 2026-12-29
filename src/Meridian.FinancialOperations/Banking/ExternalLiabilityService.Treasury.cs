using System.Text.Json;
using Meridian.Contracts.Banking;
using Meridian.Contracts.PrivateCapital;
using Meridian.Contracts.SecurityMaster;
using Meridian.Core.ReferenceData;
using Meridian.Storage.FundAccounts;

namespace Meridian.FinancialOperations.Banking;

public sealed partial class ExternalLiabilityService
{
    private const string ConfirmationKind = "treasury-institution";
    private const string PledgeKind = "treasury-pledge";
    private const string FundingKind = "treasury-funding-date";

    public async Task<TreasuryRegister> ReadRegisterAsync(PrivateCapitalScope scope, string profile, CancellationToken ct)
    {
        var rows = await store.ReadAsync(scope, ct).ConfigureAwait(false);
        return new(ReadEntries<ConfirmInstitutionRequest>(rows, ConfirmationKind, profile),
            ReadEntries<RecordHoldingPledgeRequest>(rows, PledgeKind, profile),
            ReadEntries<RecordFundingDateRequest>(rows, FundingKind, profile));
    }

    private static TreasuryEntry<T>[] ReadEntries<T>(
        IReadOnlyList<PrivateCapitalStoredRecord> rows, string kind, string profile) =>
        rows.Where(r => r.Kind == kind)
            .Select(row => JsonSerializer.Deserialize<TreasuryEntry<T>>(row.Payload, Json)
                ?? throw new InvalidDataException("Unreadable treasury observation."))
            .Where(entry => string.Equals(entry.FundProfileId, profile, StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(entry => entry.RecordedAt).ToArray();

    private static string RequiredText(string value, string field, int limit = MaximumTextLength) =>
        Text(value, field, limit) ?? throw new BankingException(field + " is required.");

    public Task<TreasuryEntry<ConfirmInstitutionRequest>> ConfirmInstitutionAsync(PrivateCapitalScope scope, string profile,
        ConfirmInstitutionRequest request, string actor, CancellationToken ct)
    {
        if (request.InstitutionId == Guid.Empty || request.AccountId.HasValue == request.FacilityId.HasValue ||
            request.AccountId == Guid.Empty || request.FacilityId == Guid.Empty)
            throw new BankingException("Select one account or facility and a confirmed institution.");
        var observation = request with
        {
            LegalName = RequiredText(request.LegalName, "Institution name", MaximumNameLength),
            SubjectVersion = RequiredText(request.SubjectVersion, "Subject version", 128),
            Reference = RequiredText(request.Reference, "Evidence reference")
        };
        return AppendEntryAsync(scope, profile, ConfirmationKind, observation, actor, request.ObservationId,
            (rows, entries) =>
            {
                RequireFacility(rows, profile, request.FacilityId);
                if (entries.Any(e => e.InstitutionId == request.InstitutionId && e.LegalName != observation.LegalName))
                    throw new BankingConflictException("The institution name differs from the confirmed name.");
                var same = entries.Where(e => e.AccountId == request.AccountId && e.FacilityId == request.FacilityId).ToArray();
                var prior = same.SingleOrDefault(entry => !same.Any(other => other.Supersedes == entry.ObservationId));
                RequireCurrent(prior?.ObservationId, request.Supersedes);
            }, ct);
    }

    public Task<TreasuryEntry<RecordHoldingPledgeRequest>> RecordPledgeAsync(PrivateCapitalScope scope, string profile,
        RecordHoldingPledgeRequest request, string actor, CancellationToken ct)
    {
        if (request.AccountId == Guid.Empty || request.LinkId == Guid.Empty || request.FacilityId == Guid.Empty ||
            request.Quantity < 0 || request.AsOf == default || request.AsOf > DateOnly.FromDateTime(_time.GetUtcNow().UtcDateTime))
            throw new BankingException("Check the holding, facility, nonnegative quantity and observation date.");
        var observation = request with
        {
            HoldingId = RequiredText(request.HoldingId, "Holding identity", 128),
            Symbol = RequiredText(request.Symbol, "Symbol", MaximumNameLength),
            Reference = RequiredText(request.Reference, "Evidence reference")
        };
        return AppendEntryAsync(scope, profile, PledgeKind, observation, actor, request.ObservationId,
            (rows, entries) =>
            {
                RequireFacility(rows, profile, request.FacilityId);
                var same = entries.Where(e => e.AccountId == observation.AccountId && e.LinkId == observation.LinkId &&
                    e.HoldingId == observation.HoldingId && e.FacilityId == observation.FacilityId).ToArray();
                var prior = same.SingleOrDefault(entry => !same.Any(other => other.Supersedes == entry.ObservationId));
                RequireCurrent(prior?.ObservationId, request.Supersedes);
                // The aggregate must be representable before any revision becomes durable.
                if (request.Quantity > 0m)
                {
                    var relevant = entries.Where(e => e.AccountId == observation.AccountId && e.LinkId == observation.LinkId &&
                        e.HoldingId == observation.HoldingId && e.FacilityId != observation.FacilityId).ToArray();
                    var superseded = relevant.Select(e => e.Supersedes).OfType<Guid>().ToHashSet();
                    if (TreasuryAmount.SumExact(relevant.Where(e => !superseded.Contains(e.ObservationId))
                        .Select(e => e.Quantity).Append(request.Quantity)) is null)
                        throw new BankingException("The combined pledge quantity cannot be represented exactly. Check the quantities.");
                }
                if ((prior is null && request.Quantity == 0) || prior?.AsOf > request.AsOf ||
                    (prior is not null && prior.Symbol != observation.Symbol))
                    throw new BankingException("Release an existing pledge or enter a current observation of the same holding.");
            }, ct);
    }

    public Task<TreasuryEntry<RecordFundingDateRequest>> RecordFundingDateAsync(PrivateCapitalScope scope, string profile,
        RecordFundingDateRequest request, string actor, CancellationToken ct)
    {
        if (request.AccountId == Guid.Empty || request.Due == default || request.Amount == 0 ||
            !ProviderCurrencyCodes.TryNormalizeMajorUnit(request.Currency, out var stated, out _) ||
            !CurrencyCodeCatalog.TryNormalizeCurrent(stated, out var currency))
            throw new BankingException("Supply an account, date, currency and signed expected amount.");
        var observation = request with
        {
            Currency = currency,
            AccountVersion = RequiredText(request.AccountVersion, "Account version", 128),
            Description = RequiredText(request.Description, "Flow description", MaximumNameLength),
            Reference = RequiredText(request.Reference, "Evidence reference")
        };
        return AppendEntryAsync(scope, profile, FundingKind, observation, actor, request.ObservationId,
            (_, entries) =>
            {
                if (request.Supersedes is { } previous)
                {
                    if (!entries.Any(e => e.AccountId == observation.AccountId && e.ObservationId == previous &&
                        !e.Closed && e.Currency == observation.Currency &&
                        (!observation.Closed || (observation.AccountVersion == e.AccountVersion &&
                            observation.Due == e.Due && observation.Amount == e.Amount && observation.Description == e.Description))) ||
                        entries.Any(e => e.Supersedes == previous))
                        throw new BankingConflictException("Review the current funding entry before changing it.");
                }
                else if (request.Closed)
                    throw new BankingException("Only an existing funding date may be closed.");
            }, ct);
    }

    private static void RequireCurrent(Guid? prior, Guid? expected)
    {
        if (prior != expected)
            throw new BankingConflictException("The observation changed. Review it before confirming again.");
    }

    private static void RequireFacility(IReadOnlyList<PrivateCapitalStoredRecord> rows, string profile, Guid? facility)
    {
        if (facility is { } id && !Decode(rows).Any(r => r.FacilityId == id &&
            string.Equals(r.FundProfileId, profile, StringComparison.OrdinalIgnoreCase)))
            throw new BankingException("The facility was not found for this fund.");
    }

    private async Task<TreasuryEntry<T>> AppendEntryAsync<T>(PrivateCapitalScope scope, string profile, string kind,
        T observation, string actor, Guid id, Action<IReadOnlyList<PrivateCapitalStoredRecord>, IEnumerable<T>> validate,
        CancellationToken ct) where T : class
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(profile);
        ArgumentException.ThrowIfNullOrWhiteSpace(actor);
        if (id == Guid.Empty)
            throw new BankingException("An observation ID is required.");
        var entry = new TreasuryEntry<T>(profile, observation, actor.Trim(), _time.GetUtcNow());
        await store.AppendAsync(scope, rows =>
        {
            if (rows.SingleOrDefault(r => r.Kind == kind && r.Id == id) is { } previous)
            {
                var retained = JsonSerializer.Deserialize<TreasuryEntry<T>>(previous.Payload, Json);
                if (retained is null || retained.FundProfileId != profile || retained.RecordedBy != entry.RecordedBy ||
                    !EqualityComparer<T>.Default.Equals(observation, retained.Observation))
                    throw new BankingConflictException("This observation ID is unavailable. Reload the current evidence.");
                entry = retained;
                return [];
            }
            validate(rows, ReadEntries<T>(rows, kind, profile).Select(e => e.Observation));
            return [new(kind, id, JsonSerializer.Serialize(entry, Json))];
        }, ct).ConfigureAwait(false);
        return entry;
    }
}

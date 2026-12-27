using System.Text.Json;
using Meridian.Contracts.DirectLending;
using Meridian.FSharp.DirectLendingInterop;

namespace Meridian.Application.DirectLending;

/// <summary>Replays servicing facts under one selected set of contractual terms. No posting or balance store.</summary>
public static class FacilityPreviewCalculator
{
    public static FacilityPreview Calculate(LoanContractDetailDto loan, IReadOnlyList<LoanEventLineageDto> history,
        FacilityPreviewRequest request, DateTimeOffset now)
    {
        var known = request.KnownAt ?? now;
        if (known > now || request.AsOf == default || loan.LoanId == Guid.Empty || loan.Borrower.BorrowerId == Guid.Empty)
            throw new ArgumentException("Provide a valid loan, borrower, calculation date and knowledge cutoff.");

        var versions = loan.TermsVersions.Where(v => v.RecordedAt <= known).OrderBy(v => v.VersionNumber).ToArray();
        var version = versions.LastOrDefault() ?? throw new ArgumentException("No terms recorded by this cutoff.");
        var terms = version.Terms;
        if (terms.BaseCurrency is < CurrencyCode.USD or >= CurrencyCode.Other ||
            versions.Any(v => v.Terms.BaseCurrency != terms.BaseCurrency))
            throw new ArgumentException("One known currency is required throughout the facility.");
        var basis = terms.DayCountBasis switch
        {
            DayCountBasis.Act360 => 360,
            DayCountBasis.Act365F => 365,
            _ => throw new ArgumentException("Only ACT/360 and ACT/365F are supported.")
        };
        var draft = request.Draft;
        if (draft != null && (draft.ExpectedVersion != version.VersionNumber || draft.ExpectedTermsHash != version.TermsHash ||
            string.IsNullOrWhiteSpace(draft.Reason)))
            throw new ArgumentException("Refresh the terms version and supply an edit reason.");

        var reference = new FacilityReference(loan.LoanId, terms.SecurityMasterReference?.SecurityId, loan.Borrower,
            terms.BaseCurrency.ToString(), version.VersionNumber, version.TermsHash,
            draft?.CommittedLimit ?? terms.CommitmentAmount, draft?.AvailableFrom ?? terms.OriginationDate,
            draft?.AvailableThrough ?? terms.MaturityDate, draft?.AnnualUnusedFeeRate ?? terms.CommitmentFeeRate ?? 0m, basis);
        if (reference.CommittedLimit <= 0 || reference.AnnualUnusedFeeRate is < 0 or > 1 ||
            reference.AvailableFrom < terms.OriginationDate || reference.AvailableThrough > terms.MaturityDate ||
            reference.AvailableThrough < reference.AvailableFrom)
            throw new ArgumentException("Check the positive limit, availability within the loan term and annual rate from 0 to 1.");

        var seen = new HashSet<Guid>();
        long expectedSequence = 1;
        var retainedVersion = 0;
        DateOnly? activated = null;
        var movements = new Dictionary<Guid, Movement>();
        var sources = new List<Guid>();
        var corrected = new HashSet<Guid>();
        foreach (var e in history.Where(e => e.RecordedAt <= known).OrderBy(e => e.AggregateVersion))
        {
            if (!seen.Add(e.EventId) || e.AggregateVersion != expectedSequence++)
                throw new ArgumentException("Duplicate servicing event or incomplete aggregate history.");
            // Fee assessment changes only FeesAccruedUnpaid, never funded principal or commitment.
            if (e.EventType is "loan.rate-reset-applied" or "loan.fee-assessed"
                or "loan.prepayment-penalty-charged" or "CollateralAdded" or "CollateralRemoved" or "CollateralValueUpdated")
                continue;
            // Terms amendments are recorded without an effective date; only servicing movements need one.
            var isContractEvent = e.EventType is "loan.created" or "loan.terms-amended";
            if (e.EventSchemaVersion != 1 || e.EventId == Guid.Empty ||
                (!isContractEvent && e.EffectiveDate is null))
                throw new ArgumentException("Missing servicing identity, effective date or unsupported schema.");
            var date = e.EffectiveDate.GetValueOrDefault();
            if (!isContractEvent && date > request.AsOf)
                continue;
            using var document = JsonDocument.Parse(e.PayloadJson);
            var payload = document.RootElement;
            if (payload.GetProperty("loanId").GetGuid() != loan.LoanId ||
                (payload.TryGetProperty("currency", out var currency) && currency.GetString() != reference.Currency))
                throw new ArgumentException("Servicing identity or currency mismatch.");
            // The PostgreSQL terms projection can omit the optional Security Master link.
            // Recover only the selected version's reference from its retained contract event.
            if (e.EventType is "loan.created" or "loan.terms-amended")
            {
                var number = e.EventType == "loan.created" ? 1 : payload.GetProperty("versionNumber").GetInt32();
                if (number != ++retainedVersion)
                    throw new ArgumentException("Inconsistent terms history.");
                if (number == version.VersionNumber && reference.SecurityId is null &&
                    payload.GetProperty("terms").TryGetProperty("securityMasterReference", out var link) &&
                    link.ValueKind == JsonValueKind.Object)
                    reference = reference with { SecurityId = link.GetProperty("securityId").GetGuid() };
                continue;
            }
            if (e.EventType == "loan.activated")
            {
                activated = date;
                continue;
            }
            if (e.EventType == "loan.daily-accrual-posted" &&
                (!payload.TryGetProperty("pikInterestAmount", out var pik) || pik.GetDecimal() == 0))
                continue;
            if (e.EventType == "loan.amount-corrected")
            {
                var target = payload.GetProperty("replacesEventId").GetGuid();
                var amount = payload.GetProperty("amount").GetDecimal();
                if (!movements.TryGetValue(target, out var original) || original.Date != date ||
                    amount <= 0 || !corrected.Add(target) || original.Amount == 0)
                    throw new ArgumentException("Expected one replacement of a prior movement on its original effective date.");
                movements[target] = original with { Amount = amount };
            }
            else
            {
                var movement = e.EventType switch
                {
                    "loan.drawdown-booked" => new Movement(date, e.AggregateVersion, Kind.Draw, payload.GetProperty("amount").GetDecimal()),
                    "loan.principal-payment-applied" => new Movement(date, e.AggregateVersion, Kind.Repay, payload.GetProperty("appliedAmount").GetDecimal()),
                    "loan.mixed-payment-applied" => new Movement(date, e.AggregateVersion, Kind.Repay,
                        PrincipalApplied(payload.GetProperty("resolution"))),
                    "loan.commitment-cancelled" => new Movement(date, e.AggregateVersion, Kind.Cancel, payload.GetProperty("amount").GetDecimal()),
                    _ => throw new ArgumentException($"Unsupported servicing event '{e.EventType}'.")
                };
                if (movement.Amount < 0 || (movement.Amount == 0 && movement.Kind != Kind.Repay))
                    throw new ArgumentException("Invalid servicing amount.");
                movements.Add(e.EventId, movement);
            }
            sources.Add(e.EventId);
        }

        if (retainedVersion != version.VersionNumber)
            throw new ArgumentException("The servicing history does not match the selected terms version.");

        decimal funded = 0, cancelled = 0;
        foreach (var movement in movements.Values.OrderBy(m => m.Date).ThenBy(m => m.Sequence))
        {
            switch (movement.Kind)
            {
                case Kind.Draw:
                    if (activated is null || movement.Date < activated || movement.Date < reference.AvailableFrom || movement.Date > reference.AvailableThrough)
                        throw new ArgumentException("Draw outside the availability window.");
                    funded += movement.Amount;
                    break;
                case Kind.Repay:
                    funded -= movement.Amount;
                    break;
                case Kind.Cancel:
                    cancelled += movement.Amount;
                    break;
            }
            if (funded < 0 || funded > reference.CommittedLimit - cancelled)
                throw new ArgumentException("Servicing would overpay principal or exceed the remaining commitment.");
        }

        var unused = reference.CommittedLimit - cancelled - funded;
        var available = activated.HasValue && request.AsOf >= reference.AvailableFrom &&
            request.AsOf <= reference.AvailableThrough ? unused : 0m;
        var fee = DirectLendingInterop.CalculateDailyAccrualAmountForDate(
            available, reference.AnnualUnusedFeeRate, (int)terms.DayCountBasis, request.AsOf);
        return new(reference, request.AsOf, known, draft?.Reason.Trim(), cancelled, funded, unused, available,
            Math.Round(fee, 2, MidpointRounding.AwayFromZero), sources);
    }

    private static decimal PrincipalApplied(JsonElement resolution)
    {
        var principal = resolution.GetProperty("breakdown").GetProperty("toPrincipal").GetDecimal();
        var excess = resolution.TryGetProperty("excessToPrincipal", out var value) ? value.GetDecimal() : 0m;
        if (principal < 0 || excess < 0)
            throw new ArgumentException("Invalid mixed payment allocation.");
        return principal + excess;
    }

    private enum Kind { Draw, Repay, Cancel }
    private sealed record Movement(DateOnly Date, long Sequence, Kind Kind, decimal Amount);
}

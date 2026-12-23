using Meridian.Contracts.AssetOperations;
using Meridian.Contracts.FixedIncome;
using Meridian.Contracts.FundStructure;
using Meridian.Contracts.SecurityMaster;

namespace Meridian.Instruments.FixedIncome;

/// <summary>
/// Which screened bonds, or other bonds of the same issuer, an account already holds. Face is used
/// because every accepted bond holding states it; market values may mix clean and dirty. It reads
/// holdings only and gives no permission to trade.
/// </summary>
public sealed class BondHoldingsOverlapService(IBondReferenceService reference, IAccountBondHoldingsSource? holdings = null)
    : IBondHoldingsOverlapService
{
    public async Task<BondHoldingsOverlapResult> CompareAsync(Guid accountId, BondHoldingsOverlapRequest request,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (accountId == Guid.Empty || request.AsOf == default || request.KnownAtUtc == default || request.KnownAtUtc.Offset != TimeSpan.Zero
            || request.SecurityIds is not { Count: > 0 and <= BondOpportunityService.MaximumBonds } ids || ids.Any(id => id == Guid.Empty)
            || request.IssuerLimit is <= 0m or > 1m)
            throw new ArgumentException($"Name 1 to {BondOpportunityService.MaximumBonds} bonds, UTC cutoffs and, if used, an issuer limit above 0 and up to 1.");
        if (holdings is null)
            throw new InvalidOperationException("Account holdings are not available on this host.");

        var candidates = new List<(Guid Id, BondReferenceDto? Bond)>();
        foreach (var id in ids.Distinct())
            candidates.Add((id, await reference.GetReferenceAsOfAsync(id, request.AsOf, ct).ConfigureAwait(false)));
        var snapshot = await holdings.GetHoldingsAsync(accountId, request.AsOf, request.KnownAtUtc, ct).ConfigureAwait(false);
        if (snapshot is null)
        {
            const string missing = "No accepted holdings snapshot exists for this account by the cutoffs";
            return new(accountId, null, null, null,
                [.. candidates.Select(row => new BondHoldingsOverlapRow(row.Id, row.Bond?.Currency ?? "", row.Bond?.IssuerName, null, [], null, missing, false))],
                [missing + ". This does not mean the account holds none of these bonds."]);
        }
        if (snapshot.AccountId != accountId || snapshot.AsOfDate > request.AsOf)
            throw new InvalidDataException("Holdings authority returned a different account or a later date.");

        var held = new List<(BondHeldPosition Position, string? Issuer)>();
        foreach (var group in snapshot.Positions.Where(line => line.SecurityId is not null && line.Bond is not null)
            .GroupBy(line => (Id: line.SecurityId!.Value, Currency: line.Currency.ToUpperInvariant())))
        {
            ct.ThrowIfCancellationRequested();
            var face = group.Sum(line => line.IsShort ? -Math.Abs(line.Bond!.CurrentFace) : line.Bond!.CurrentFace);
            if (face == 0m)
                continue;
            var bond = await reference.GetReferenceAsOfAsync(group.Key.Id, request.AsOf, ct).ConfigureAwait(false);
            held.Add((new(group.Key.Id, bond?.DisplayName ?? group.First().SecurityName ?? group.First().Identifier, group.Key.Currency, face),
                Issuer(bond?.IssuerName)));
        }
        var unidentified = snapshot.Positions.Where(line => (line.SecurityId is null || line.Bond is null) && !IsKnownNotToBeABond(line)).ToArray();

        var rows = candidates.Select(candidate =>
        {
            var currency = candidate.Bond?.Currency.ToUpperInvariant() ?? "";
            var issuer = Issuer(candidate.Bond?.IssuerName);
            var own = held.FirstOrDefault(row => row.Position.SecurityId == candidate.Id).Position;
            var related = issuer is null ? [] : held.Where(row => row.Position.SecurityId != candidate.Id
                && string.Equals(row.Issuer, issuer, StringComparison.OrdinalIgnoreCase)).Select(row => row.Position)
                .OrderBy(row => row.DisplayName, StringComparer.Ordinal).ThenBy(row => row.SecurityId).ToArray();
            var inCurrency = held.Where(row => row.Position.Currency == currency).ToArray();
            // An unknown issuer or an unidentified line could belong to this issuer, so the share would be understated.
            var reason = issuer is null ? "The candidate's issuer is not recorded"
                : unidentified.Any(line => string.Equals(line.Currency, currency, StringComparison.OrdinalIgnoreCase))
                    ? $"Some {currency} holdings are not identified as bonds with a recorded face"
                : inCurrency.Any(row => row.Issuer is null) ? $"Some {currency} bonds held have no recorded issuer" : null;
            var total = inCurrency.Sum(row => Math.Abs(row.Position.CurrentFace));
            decimal? share = reason is not null ? null : total == 0m ? 0m
                : inCurrency.Where(row => string.Equals(row.Issuer, issuer, StringComparison.OrdinalIgnoreCase))
                    .Sum(row => Math.Abs(row.Position.CurrentFace)) / total;
            return new BondHoldingsOverlapRow(candidate.Id, currency, issuer, own, related, share, reason,
                share is { } known && request.IssuerLimit is { } limit && known >= limit);
        }).ToArray();

        var notes = new List<string>
        {
            "Issuers are matched on the exact recorded name; affiliates and renamed issuers are not combined.",
            "Shares use current face within one currency, before any purchase. Nothing is converted, reserved or ordered."
        };
        if (snapshot.AsOfDate < request.AsOf)
            notes.Insert(0, $"The latest accepted holdings are from {snapshot.AsOfDate:yyyy-MM-dd}, before the screen date.");
        if (unidentified.Length > 0)
            notes.Insert(0, $"{unidentified.Length} holding(s) could not be identified as bonds with a recorded face: "
                + string.Join(", ", unidentified.Take(5).Select(line => line.Identifier)) + (unidentified.Length > 5 ? " and others." : "."));
        return new(accountId, snapshot.AsOfDate, snapshot.BatchId, snapshot.SourceContentHash, rows, notes);
    }

    private static string? Issuer(string? name) => string.IsNullOrWhiteSpace(name) ? null : name.Trim();

    private static bool IsKnownNotToBeABond(CustodianPositionLineDto line)
        => line.Bond is null && SecurityAssetClassCatalog.TryGet(line.AssetClass, out var descriptor) && !descriptor.CarriesBondCouponStructure;
}

using System.Globalization;
using Meridian.Application.Subscriptions.HoldingsMigration;
using Meridian.Contracts.FundStructure;
using Meridian.Contracts.Ledger;
using Meridian.Contracts.SecurityMaster;

namespace Meridian.Application.Accounting.AccountOpening;

/// <summary>One lot ready to post, with the security it belongs to.</summary>
internal sealed record AccountOpeningLot(
    SecurityDetailDto Security, string Symbol, string LotId, DateOnly AcquiredDate, DateOnly HoldingPeriodStart, AccountOpeningLotPart Part);

/// <summary>The opening read from one accepted statement and one lot file, before anything is written.</summary>
internal sealed record AccountOpeningDraft(
    decimal? Cash, IReadOnlyList<AccountOpeningLot> Lots, IReadOnlyList<LedgerAccountOpeningPositionDto> Positions,
    IReadOnlyList<string> Blockers, IReadOnlyList<string> Notes)
{
    public decimal SecuritiesCost => Lots.Sum(static lot => lot.Part.Cost);
}

/// <summary>
/// Compares the lots a broker lists with the positions its statement shows. It never fills a gap: a
/// missing cost, date or identity is named and stops the opening.
/// </summary>
internal static class AccountOpeningReview
{
    /// <param name="find">The security a statement or lot identifier names, or null when it is not known for certain.</param>
    public static AccountOpeningDraft Read(string currency, DateOnly statementDate, AccountBalanceSnapshotDto? balance,
        IReadOnlyList<CustodianPositionLineDto> lines, LotExchangeStage? file, Func<string?, string?, Guid?, SecurityDetailDto?> find)
    {
        var blockers = new List<string>();
        var notes = new List<string>();
        var openingAt = OpeningInstant(statementDate);

        if (balance is null)
            blockers.Add("The accepted statement has no cash balance for this date. Accept the statement again.");
        else if (!Same(balance.Currency, currency))
            blockers.Add($"The statement is in {balance.Currency} and the book is kept in {currency}. Openings in another currency are not supported yet.");
        else if (balance.CashBalance < 0m)
            blockers.Add("The account owes cash to the broker. Openings with a margin loan are not supported yet.");
        if (balance is { AccruedInterest: not (null or 0m) } || lines.Any(static line => line.AccruedInterest is not (null or 0m)))
            blockers.Add("The statement includes accrued interest. Openings with bonds are not supported yet.");
        if (balance is { PendingSettlement: not (null or 0m) })
            blockers.Add("The statement includes unsettled trades. Open the books from a statement without any.");

        var statement = new Dictionary<Guid, (SecurityDetailDto Security, string Symbol, string? Name, decimal Quantity)>();
        var refused = new HashSet<Guid>();
        var positions = new List<LedgerAccountOpeningPositionDto>();
        foreach (var line in lines.Where(static line => line.Quantity != 0m).OrderBy(static line => line.Identifier, StringComparer.OrdinalIgnoreCase))
        {
            var problem = !Same(line.Currency, currency) ? $"is held in {line.Currency}, and the book is kept in {currency}"
                : line.IsShort || line.Quantity < 0m ? "is a short position, which openings do not support yet"
                : AccountOpeningLotCost.Scale(line.ContractMultiplier ?? 1m) != 0 || line.ContractMultiplier is not (null or 1m) ? "is not a share or fund, so openings do not support it yet"
                : null;
            var security = find(line.IdentifierType, line.Identifier, line.SecurityId);
            problem ??= Unsupported(security, currency, openingAt);
            if (problem is null && !statement.TryAdd(security!.SecurityId, (security, line.Identifier, line.SecurityName, line.Quantity)))
                problem = "names a security the statement already lists, so it may be counted twice";
            if (problem is null)
                continue;
            if (security is not null)
                refused.Add(security.SecurityId);
            blockers.Add($"{line.Identifier} {problem}.");
            positions.Add(new(line.Identifier, line.SecurityName, Text(line.Quantity), null, null, 0, false));
        }

        if (file is null)
        {
            if (statement.Count > 0)
                blockers.Add("Choose the broker's lot file for this date. It gives the purchase date and cost of each holding.");
            foreach (var held in statement.Values)
                positions.Add(new(held.Symbol, held.Name, Text(held.Quantity), null, null, 0, false));
            return new(balance?.CashBalance, [], Sorted(positions), blockers, notes);
        }

        if (file.Status != HoldingsStageStatus.Ready || file.AsOfDate != statementDate)
            blockers.Add($"The lot file must be free of errors and dated {statementDate:yyyy-MM-dd}.");
        notes.Add($"The lot file names account {file.AccountId ?? "(none)"}. Check that it is this account.");

        var lots = new List<AccountOpeningLot>();
        var stated = new Dictionary<Guid, (string Symbol, decimal Quantity, decimal Cost, int Lots)>();
        var divided = 0;
        foreach (var row in file.AcceptedLots)
        {
            var label = $"Lot row {row.RowNumber} ({row.InstrumentId})";
            var security = find(row.InstrumentIdType, row.InstrumentId, null);
            var problem = !Same(row.Currency, currency) ? $"is in {row.Currency}, and the book is kept in {currency}"
                : row.Quantity is not > 0m ? "is a short lot, which openings do not support yet"
                : Unsupported(security, currency, openingAt)
                    ?? (row.AcquisitionDate is null ? "has no purchase date" : null)
                    ?? (row.AcquisitionDate > statementDate ? "was bought after the statement date" : null);
            // The ledger keeps ten decimals of an amount; a stated cost per unit can imply more.
            decimal? cost = LotCost.Of(row) is { } known ? decimal.Round(known.Amount, 10, MidpointRounding.AwayFromZero) : null;
            problem ??= cost is null ? "has no cost" : cost == 0m ? "has a cost of zero, which openings do not support yet" : null;
            var parts = problem is null ? AccountOpeningLotCost.Split(row.Quantity!.Value, cost!.Value) : null;
            if (problem is null && parts is null)
                problem = "has a quantity or cost with more decimals than the ledger can hold exactly";
            if (security is not null && row.Quantity is { } quantity)
            {
                var sum = stated.GetValueOrDefault(security.SecurityId, (row.InstrumentId!, 0m, 0m, 0));
                stated[security.SecurityId] = (sum.Item1, sum.Item2 + quantity, sum.Item3 + (cost ?? 0m), sum.Item4 + 1);
            }

            if (problem is not null)
            {
                blockers.Add($"{label} {problem}.");
                continue;
            }

            if (parts!.Count > 1)
                divided++;
            var identity = string.IsNullOrWhiteSpace(row.LotId) ? $"row {row.RowNumber}" : row.LotId.Trim();
            lots.AddRange(parts.Select((part, index) => new AccountOpeningLot(security!, Symbol(security!, row.InstrumentId!),
                parts.Count == 1 ? identity : $"{identity} part {index + 1}", row.AcquisitionDate!.Value, row.EffectiveHoldingStart!.Value, part)));
        }

        if (divided > 0)
            notes.Add($"{divided} {(divided == 1 ? "lot has a cost" : "lots have costs")} that cannot be written as one exact cost per share. "
                + "Each is kept as two or three lots with the same dates; the total quantity and cost are the broker's.");
        foreach (var id in statement.Keys.Union(stated.Keys.Where(id => !refused.Contains(id))))
        {
            var held = statement.TryGetValue(id, out var position) ? position : default;
            var sum = stated.TryGetValue(id, out var total) ? total : default;
            var symbol = held.Symbol ?? sum.Symbol;
            var matches = held.Quantity == sum.Quantity;
            if (!matches)
                blockers.Add(sum.Lots == 0 ? $"{symbol}: the lot file has no lots for this holding."
                    : held.Symbol is null ? $"{symbol}: the lot file lists it, but the statement does not."
                    : $"{symbol}: the statement shows {Text(held.Quantity)} and the lots add up to {Text(sum.Quantity)}.");
            positions.Add(new(symbol, held.Name, held.Symbol is null ? null : Text(held.Quantity),
                sum.Lots == 0 ? null : Text(sum.Quantity), sum.Lots == 0 ? null : Text(sum.Cost), sum.Lots, matches));
        }

        return new(balance?.CashBalance, lots, Sorted(positions), blockers, notes);
    }

    /// <summary>Start of the day after the statement, when the opening takes effect.</summary>
    public static DateTimeOffset OpeningInstant(DateOnly statementDate)
        => new(statementDate.AddDays(1), TimeOnly.MinValue, TimeSpan.Zero);

    public static string Text(decimal value) => value.ToString("0.############################", CultureInfo.InvariantCulture);

    /// <summary>Why the books cannot hold the security at that time, or null when they can.</summary>
    public static string? Unsupported(SecurityDetailDto? security, string currency, DateTimeOffset openingAt)
        => security is null ? "is not matched to exactly one security in the Security Master"
            : security.Status != SecurityStatusDto.Active || security.EffectiveTo < openingAt ? "is not active in the Security Master"
            : security.EffectiveFrom > openingAt ? $"starts on {security.EffectiveFrom:yyyy-MM-dd} in the Security Master, after this date; correct its start date"
            : !Same(security.Currency, currency) ? $"is a {security.Currency} security, and the book is kept in {currency}"
            : SecurityAssetClassCatalog.ResolveLabel(security.AssetClass, out var descriptor) != SecurityAssetClassLabelResolution.Resolved
                || descriptor is not { SupportsEquityClassification: true } ? "is not a share or fund, so it is not supported yet"
            : null;

    public static string Symbol(SecurityDetailDto security, string stated)
        => (security.Identifiers.FirstOrDefault(static id => id.Kind == SecurityIdentifierKind.Ticker && id.IsPrimary)
            ?? security.Identifiers.FirstOrDefault(static id => id.Kind == SecurityIdentifierKind.Ticker))?.Value.Trim().ToUpperInvariant()
            ?? stated.Trim().ToUpperInvariant();

    private static LedgerAccountOpeningPositionDto[] Sorted(IEnumerable<LedgerAccountOpeningPositionDto> positions)
        => [.. positions.OrderBy(static position => position.Symbol, StringComparer.OrdinalIgnoreCase)];

    private static bool Same(string? left, string? right)
        => !string.IsNullOrWhiteSpace(left) && string.Equals(left.Trim(), right?.Trim(), StringComparison.OrdinalIgnoreCase);
}

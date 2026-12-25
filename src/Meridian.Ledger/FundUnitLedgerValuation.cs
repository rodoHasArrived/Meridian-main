using System.Text.Json.Serialization;
using Meridian.Contracts.Ledger;

namespace Meridian.Ledger;

/// <summary>How a class valuation was read from the ledger.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<FundLedgerValuationBasis>))]
public enum FundLedgerValuationBasis
{
    /// <summary>The book holds one class, so its assets and liabilities are the class's.</summary>
    SingleClassBook = 0,

    /// <summary>The book holds several classes; the movement since their common prior dealing is allocated pro rata.</summary>
    ClassAllocation = 1,

    /// <summary>No valuation can be read; <see cref="FundLedgerValuation.Reason"/> says why.</summary>
    Unavailable = 2,
}

/// <summary>
/// A class valuation read from the ledger for a dealing on <see cref="ValuationDate"/>: the lines a
/// dealing can be priced on, with where each came from. The capital journals of a dealing valued
/// on that date are left out, so the figure is the net assets before dealing. A line whose
/// account is evidenced in another functional currency has no amount, which blocks the strike.
/// </summary>
/// <param name="BookNetAssets">Ledger net assets of the whole book before dealing.</param>
/// <param name="ClassNetAssets">The class's net assets these lines add up to; null when unavailable.</param>
public sealed record FundLedgerValuation(
    string ShareClassId,
    DateOnly ValuationDate,
    FundLedgerValuationBasis Basis,
    decimal? BookNetAssets,
    decimal? ClassNetAssets,
    IReadOnlyList<FundValuationLine> Lines,
    IReadOnlyList<FundClassNavAllocation> Allocation,
    string? Reason);

[JsonConverter(typeof(JsonStringEnumConverter<FundLedgerValuationCheckStatus>))]
public enum FundLedgerValuationCheckStatus
{
    /// <summary>The struck net assets agree with the ledger within the tolerance.</summary>
    Agrees = 0,

    /// <summary>The ledger now states different net assets for the valuation date than the dealing was struck on.</summary>
    Differs = 1,

    /// <summary>The ledger cannot be compared for this date; see the reason.</summary>
    NotComparable = 2,
}

/// <summary>One valuation date's struck net assets, summed over the classes dealt at it, against the ledger now.</summary>
/// <param name="StruckNetAssets">
/// Net assets before dealing that the classes' strikes on this date were priced on. When a class dealt more
/// than once on the valuation, each dealing is taken back to before the first and the one furthest from the ledger is given.
/// </param>
/// <param name="LedgerNetAssets">Ledger net assets before dealing at the close of the valuation date, as the ledger reads now.</param>
/// <param name="Variance">Ledger less struck; positive when the ledger now holds more.</param>
public sealed record FundLedgerValuationCheckRow(
    DateOnly ValuationDate,
    IReadOnlyList<string> ShareClassIds,
    IReadOnlyList<Guid> ActivityIds,
    decimal StruckNetAssets,
    decimal? LedgerNetAssets,
    decimal? Variance,
    FundLedgerValuationCheckStatus Status,
    string? Reason);

/// <summary>
/// Every dealing in effect in a book compared with the ledger as it reads now, so a back-dated
/// journal or an FX revaluation posted after a strike shows as a difference on the strikes it
/// changes. Nothing is repriced; a difference is resolved by correcting the dealing or the journal.
/// </summary>
public sealed record FundLedgerValuationCheck(
    PrivateCapitalScopeDto Scope,
    decimal Tolerance,
    IReadOnlyList<FundLedgerValuationCheckRow> Rows)
{
    public bool Agrees => Rows.All(static row => row.Status != FundLedgerValuationCheckStatus.Differs);
}

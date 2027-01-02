using Meridian.Contracts.Banking;

namespace Meridian.FinancialOperations.Reconciliation.Connectors;

/// <summary>
/// Historical statement evidence only. The difference has no implied cause or spending authority.
/// The file digest plus the validation result's selector identifies the source without printing an account.
/// </summary>
public sealed record StatementClosingCash(
    string ConnectorId,
    string SourceSha256,
    DateOnly? AsOf,
    string? Currency,
    decimal? Booked,
    decimal? Available,
    decimal? BookedMinusAvailable,
    string? Limitation);

/// <summary>
/// Per-validation, constant-space side channel. Never append a second balance to the canonical
/// rows consumed by publication, continuity, duplicate detection or journal preparation.
/// </summary>
internal sealed class ClosingCashCapture
{
    private DateOnly? _date;
    private string? _currency;
    private decimal? _booked;
    private decimal? _available;
    private string? _refusal;

    public void Refuse(string reason) => _refusal ??= reason;

    public void Observe(DateOnly date, string currency, decimal amount, bool available)
    {
        if (_date.HasValue && (_date != date || _currency != currency))
        {
            Refuse("incompatible-date-or-currency");
            return;
        }

        _date = date;
        _currency = currency;
        ref var slot = ref (available ? ref _available : ref _booked);
        if (slot.HasValue)
            Refuse("multiple-balances");
        else
            slot = amount;
    }

    public StatementClosingCash? Finish(StatementParseResult parse)
    {
        if (parse.ConnectorId is not (Camt.Camt053StatementConnector.ConnectorId or Bai2.Bai2StatementConnector.ConnectorId))
            return null;

        var hash = parse.Fingerprint.Sha256;
        if (_refusal is not null)
            return new(parse.ConnectorId, hash, null, null, null, null, null, _refusal);

        decimal? difference = _booked is decimal booked && _available is decimal available
            ? TreasuryAmount.SumExact([booked, -available])
            : null;
        var limitation = (_booked, _available) switch
        {
            (null, null) => "no-closing-balances",
            (null, _) => "booked-not-reported",
            (_, null) => "available-not-reported",
            _ when difference is null => "difference-out-of-range",
            _ => null
        };
        return new(parse.ConnectorId, hash, _date, _currency, _booked, _available, difference, limitation);
    }
}

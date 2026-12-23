namespace Meridian.Ledger;

/// <summary>The side on which an account normally carries its balance.</summary>
public enum LedgerNormalBalance
{
    Debit,
    Credit
}

/// <summary>
/// One account of the standard posting chart. <see cref="NormalBalance"/> is stated rather than derived,
/// because contra accounts (loan discount, accumulated depreciation) carry the opposite side from their type.
/// It describes presentation only: ledger balances stay signed by <see cref="AccountType"/>.
/// <see cref="ParentPath"/> is a heading for rollups; it has no code and cannot be posted to.
/// </summary>
public sealed record LedgerAccountRegistration(
    LedgerAccountRole Role,
    string Code,
    string Name,
    LedgerAccountType AccountType,
    LedgerNormalBalance NormalBalance,
    string ParentPath);

using System.Text;
using Meridian.Storage.FundAccounts;
using Microsoft.AspNetCore.DataProtection;

namespace Meridian.Ui.Shared.Services;

internal sealed class FinancialCursorProtector(IDataProtectionProvider provider) : IFinancialCursorProtector
{
    private IDataProtector For(string scope) => provider.CreateProtector("Meridian.FinancialSync.Cursor.v1", scope);
    public byte[] Protect(string scope, string cursor) => For(scope).Protect(Encoding.UTF8.GetBytes(cursor));
    public string Unprotect(string scope, byte[] value) => Encoding.UTF8.GetString(For(scope).Unprotect(value));
}

using Meridian.Contracts.FundStructure;
using Meridian.Execution.Events;
using Meridian.PortfolioRecords.Accounts;
using Meridian.Storage.Ledger;

namespace Meridian.Ui.Shared.Services;

/// <summary>
/// Reads the fund, entity and currency a broker account's fills post with, from the ledger book and
/// the fund account. Anything missing or inconsistent is refused, which keeps the fill pending.
/// </summary>
public sealed class BrokerFillLedgerScopeReader(ILedgerJournalStore ledger, IAccountQueryService accounts, Guid ledgerBookId)
{
    // Broker lots exist only for USD securities, so a book in another currency would need a rate.
    private const string SupportedCurrency = "USD";

    public async Task<BrokerFillLedgerScope> ReadAsync(string financialAccountId, CancellationToken ct = default)
    {
        if (!Guid.TryParse(financialAccountId, out var accountId)
            || await accounts.GetAccountAsync(accountId, ct).ConfigureAwait(false) is not { } account)
            throw Refuse(financialAccountId, "it is not a known fund account");
        if (account.EntityId is not { } entityId || entityId == Guid.Empty)
            throw Refuse(financialAccountId, "the fund account names no legal entity; set one");
        var book = await ledger.GetLedgerBookAsync(ledgerBookId, ct).ConfigureAwait(false)
            ?? throw Refuse(financialAccountId, $"ledger book '{ledgerBookId:D}' is unavailable");
        if (!string.Equals(book.BaseCurrency, SupportedCurrency, StringComparison.OrdinalIgnoreCase))
            throw Refuse(financialAccountId, $"ledger book '{ledgerBookId:D}' is kept in {book.BaseCurrency}, and broker fills post only to {SupportedCurrency} books");
        Guid? owner = book.FundStructureNodeKind switch
        {
            FundStructureNodeKindDto.Account => accountId,
            FundStructureNodeKindDto.Entity => entityId,
            FundStructureNodeKindDto.Fund => account.FundId,
            FundStructureNodeKindDto.Sleeve => account.SleeveId,
            FundStructureNodeKindDto.Vehicle => account.VehicleId,
            // The account does not say which organization, business, client or portfolio it is in.
            _ => throw Refuse(financialAccountId, $"ledger book '{ledgerBookId:D}' has an owner of kind {book.FundStructureNodeKind}, which a fund account cannot be checked against")
        };
        if (owner != book.FundStructureNodeId)
            throw Refuse(financialAccountId, $"it does not belong to the {book.FundStructureNodeKind} that owns ledger book '{ledgerBookId:D}'");
        return new(book.FundProfileId, entityId.ToString("D"), SupportedCurrency);
    }

    private static InvalidDataException Refuse(string account, string reason)
        => new($"Fills of account '{account}' stay pending because their ledger scope is unknown: {reason}.");
}

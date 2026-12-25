using System.Globalization;
using Meridian.Contracts.Workstation;
using Meridian.Execution.Sdk;

namespace Meridian.Ui.Shared.Services;

// Holdings moved in or out without cash change an account's value and leave no cash row, so a return
// would count them as a gain or loss. The typed activity that identifies them is retained here.
public sealed partial class BrokeragePortfolioSyncService
{
    /// <summary>
    /// One retained activity that moved holdings without cash, or that might have:
    /// <paramref name="Identified"/> is false when the broker's type is not one Meridian recognizes.
    /// </summary>
    private sealed record RetainedHoldingTransfer(string EventId, string ProviderCode, DateTimeOffset EffectiveAt,
        string? Symbol, decimal? Quantity, bool Identified);

    // Null means the source reports no typed activity at all, which is not the same as no transfer.
    private static RetainedHoldingTransfer[]? MapHoldingTransfers(
        BrokerageActivitySnapshotDto? current, BrokerageActivitySnapshotDto? retained)
    {
        if (retained is null || (current?.Activities is null && retained.Activities is null or { Count: 0 }))
            return null;

        var cashMoved = retained.CashTransactions.Where(static row => row.Amount != 0m)
            .Select(static row => row.TransactionId).ToHashSet(StringComparer.Ordinal);
        return (retained.Activities ?? [])
            .Where(item => IsHoldingTransfer(item.Subtype)
                || (item.Subtype == BrokerageActivitySubtype.Other && !cashMoved.Contains(item.EventId)))
            .Select(static item => new RetainedHoldingTransfer(item.EventId, item.ProviderCode, item.EffectiveAt,
                item.Symbol, item.Quantity, IsHoldingTransfer(item.Subtype)))
            .OrderBy(static item => item.EffectiveAt)
            .ThenBy(static item => item.EventId, StringComparer.Ordinal)
            .ToArray();
    }

    private static bool IsHoldingTransfer(BrokerageActivitySubtype subtype) => subtype is
        BrokerageActivitySubtype.AcatsSecurity or BrokerageActivitySubtype.SecurityTransfer
        or BrokerageActivitySubtype.SecurityJournal;

    /// <summary>
    /// Says that a transfer of holdings falls on or between two balance dates, or that the evidence
    /// cannot rule one out. A transfer on either date counts: that day's balance may or may not hold it.
    /// </summary>
    private static (string? Transferred, string? NotRuledOut) DescribeHoldingTransfers(
        IReadOnlyList<RetainedHoldingTransfer>? transfers, DateOnly opening, DateOnly closing)
    {
        if (transfers is null)
            return (null, "The retained activity does not show whether holdings were transferred in or out. A transfer would look like a gain or loss.");

        var inPeriod = transfers.Where(item => DateOnly.FromDateTime(item.EffectiveAt.UtcDateTime) is var date
            && date >= opening && date <= closing).ToArray();
        var identified = inPeriod.Where(static item => item.Identified).ToArray();
        var unknown = inPeriod.Length - identified.Length;
        return (
            identified.Length == 0 ? null
                : $"Holdings were transferred in or out: {string.Join("; ", identified.Select(DescribeHoldingTransfer))}. "
                    + "The value moved is not known, so it cannot be told apart from a gain or loss. Choose dates that do not include the transfer.",
            unknown == 0 ? null
                : $"{unknown} activity record(s) have a type Meridian does not recognize. If one moved holdings in or out, it would look like a gain or loss.");
    }

    private static string DescribeHoldingTransfer(RetainedHoldingTransfer item)
        => string.Join(" ", new[]
        {
            IsoDate(DateOnly.FromDateTime(item.EffectiveAt.UtcDateTime)),
            item.ProviderCode,
            item.Quantity?.ToString("0.############", CultureInfo.InvariantCulture),
            item.Symbol
        }.Where(static part => !string.IsNullOrWhiteSpace(part)));
}

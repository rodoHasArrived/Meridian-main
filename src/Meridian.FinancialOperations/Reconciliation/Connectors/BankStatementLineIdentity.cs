using System.Globalization;
using Meridian.Contracts.Integrity;

namespace Meridian.FinancialOperations.Reconciliation.Connectors;

/// <summary>Preserve the original upload identifiers when the same file arrives by a different channel.</summary>
public static class BankStatementLineIdentity
{
    public static Guid Batch(Guid accountId, string bankName, string sourceDigest, DateOnly? overrideDate = null,
        string? selector = null)
    {
        // Earlier uploads used uppercase hex and an optional suffix only for out-of-file dates.
        var key = $"bank-statement-batch|{accountId:N}|{bankName}|{sourceDigest.ToUpperInvariant()}";
        if (overrideDate is { } date)
            key += "|" + date.ToString("yyyyMMdd", CultureInfo.InvariantCulture);
        if (!string.IsNullOrEmpty(selector))
            key += "|" + selector;
        return Id(key);
    }

    public static Guid Line(Guid batchId, int ordinal, DateOnly booking, DateOnly valueDate,
        decimal amount, string currency, string activity, string? reference, string description) =>
        Id(FormattableString.Invariant($"bank-statement-line|{batchId:N}|{ordinal}|{booking:yyyyMMdd}|{valueDate:yyyyMMdd}|{amount}|{currency}|{activity}|{reference}|{description}"));

    private static Guid Id(string value) => new(Sha256Digest.ComputeBytesUtf8(value).AsSpan(0, 16));
}

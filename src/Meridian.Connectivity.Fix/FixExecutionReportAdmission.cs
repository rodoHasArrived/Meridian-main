using Meridian.Execution.Sdk;
using QuickFix;
using QuickFix.Fields;

namespace Meridian.Connectivity.Fix;

/// <summary>
/// Meridian's admission rules for FIX 4.4 ExecutionReports received on a drop-copy session.
/// QuickFIX/n has already validated framing, checksum, sequence and data-dictionary structure;
/// these rules decide whether the content can be attributed to the configured account without
/// guessing. Anything ambiguous is rejected with a reason and quarantined, never coerced.
/// </summary>
public sealed class FixExecutionReportAdmission
{
    private readonly FixDropCopyOptions _options;

    public FixExecutionReportAdmission(FixDropCopyOptions options)
    {
        _options = options ?? throw new ArgumentNullException(nameof(options));
    }

    public FixAdmissionResult Admit(Message message, DateTimeOffset receivedAtUtc)
    {
        ArgumentNullException.ThrowIfNull(message);

        if (!TryGetString(message.Header, Tags.MsgType, out var msgType) || msgType != MsgType.EXECUTION_REPORT)
            return FixAdmissionResult.Reject($"MsgType '{msgType}' is not an ExecutionReport (35=8).");
        if (!TryGetString(message.Header, Tags.BeginString, out var beginString) ||
            beginString != FixDropCopyOptions.SupportedBeginString)
            return FixAdmissionResult.Reject($"BeginString '{beginString}' is not {FixDropCopyOptions.SupportedBeginString}.");

        string? missing = FirstMissing(message, Tags.ExecID, Tags.OrderID, Tags.ExecType, Tags.OrdStatus,
            Tags.Symbol, Tags.Side, Tags.TransactTime);
        if (missing is not null)
            return FixAdmissionResult.Reject($"Required field {missing} is absent.");

        var execId = message.GetString(Tags.ExecID);
        var orderId = message.GetString(Tags.OrderID);
        var symbol = message.GetString(Tags.Symbol);
        if (string.IsNullOrWhiteSpace(execId) || string.IsNullOrWhiteSpace(orderId) || string.IsNullOrWhiteSpace(symbol))
            return FixAdmissionResult.Reject("ExecID (17), OrderID (37) and Symbol (55) must be non-empty.");

        if (!TryGetString(message, Tags.Account, out var account) || string.IsNullOrWhiteSpace(account))
            return FixAdmissionResult.Reject("Account (1) is absent; the report cannot be attributed to an account.");
        if (!string.Equals(account, _options.AccountId, StringComparison.Ordinal))
            return FixAdmissionResult.Reject($"Account '{account}' is not the configured account for this session.");

        var execType = message.GetChar(Tags.ExecType);
        var kind = execType switch
        {
            ExecType.TRADE => FixExecutionKind.Trade,
            ExecType.TRADE_CORRECT => FixExecutionKind.TradeCorrect,
            ExecType.TRADE_CANCEL => FixExecutionKind.TradeCancel,
            // FIX 4.2 partial-fill/fill exec types are not valid in FIX 4.4; guessing their meaning
            // would risk double counting with a later 150=F.
            '1' or '2' => (FixExecutionKind?)null,
            _ => FixExecutionKind.OrderStatus
        };
        if (kind is null)
            return FixAdmissionResult.Reject($"ExecType '{execType}' is a FIX 4.2 fill code and is not valid in FIX 4.4.");

        var sideCode = message.GetChar(Tags.Side);
        (OrderSide Side, bool IsShort)? side = sideCode switch
        {
            Side.BUY => (OrderSide.Buy, false),
            Side.SELL => (OrderSide.Sell, false),
            Side.SELL_SHORT or Side.SELL_SHORT_EXEMPT => (OrderSide.Sell, true),
            _ => null
        };
        if (side is null)
            return FixAdmissionResult.Reject($"Side '{sideCode}' has no unambiguous buy/sell meaning.");

        DateTimeOffset transactTime;
        try
        {
            transactTime = new DateTimeOffset(DateTime.SpecifyKind(message.GetDateTime(Tags.TransactTime), DateTimeKind.Utc));
        }
        catch (Exception ex) when (ex is FieldConvertError or FormatException)
        {
            return FixAdmissionResult.Reject("TransactTime (60) is not a valid UTCTimestamp.");
        }
        if (transactTime - receivedAtUtc > _options.MaximumFutureClockSkew)
            return FixAdmissionResult.Reject("TransactTime (60) lies further in the future than the configured clock-skew tolerance.");

        string? execRefId = null;
        if (kind is FixExecutionKind.TradeCorrect or FixExecutionKind.TradeCancel)
        {
            if (!TryGetString(message, Tags.ExecRefID, out execRefId) || string.IsNullOrWhiteSpace(execRefId))
                return FixAdmissionResult.Reject("Trade correct/cancel without ExecRefID (19) cannot be applied.");
            if (execRefId == execId)
                return FixAdmissionResult.Reject("ExecRefID (19) cannot reference the report's own ExecID.");
        }

        decimal? lastQty = null, lastPx = null;
        string? currency = null;
        decimal? commission = null;
        string? commissionNote = null;
        if (kind is FixExecutionKind.Trade or FixExecutionKind.TradeCorrect)
        {
            if (!TryGetDecimal(message, Tags.LastQty, out var qty) || qty <= 0m)
                return FixAdmissionResult.Reject("LastQty (32) must be present and positive for an execution.");
            if (!TryGetDecimal(message, Tags.LastPx, out var px) || px <= 0m)
                return FixAdmissionResult.Reject("LastPx (31) must be present and positive for an execution.");
            if (!TryGetString(message, Tags.Currency, out currency) || string.IsNullOrWhiteSpace(currency))
                return FixAdmissionResult.Reject("Currency (15) is absent; the execution's monetary unit is unknown.");
            if (!string.Equals(currency, _options.AccountCurrency, StringComparison.Ordinal))
                return FixAdmissionResult.Reject(
                    $"Currency '{currency}' differs from account currency '{_options.AccountCurrency}'; no FX conversion is performed.");
            lastQty = qty;
            lastPx = px;
            (commission, commissionNote) = ReadCommission(message, currency);
            if (commissionNote == InvalidCommission)
                return FixAdmissionResult.Reject("Commission (12) is present but is not a valid non-negative amount.");
        }

        TryGetString(message, Tags.ClOrdID, out var clOrdId);
        TryGetString(message, Tags.LastMkt, out var venue);
        TryGetString(message, Tags.SecurityID, out var securityId);
        TryGetString(message, Tags.SecurityIDSource, out var securityIdSource);
        TryGetString(message.Header, Tags.SenderCompID, out var sender);
        ulong seq = message.Header.IsSetField(Tags.MsgSeqNum) ? message.Header.GetULong(Tags.MsgSeqNum) : 0UL;
        var possDup = message.Header.IsSetField(Tags.PossDupFlag) && message.Header.GetBoolean(Tags.PossDupFlag);

        return FixAdmissionResult.Admit(new FixExecutionRecord(
            kind.Value,
            execId,
            execRefId,
            orderId,
            clOrdId,
            account,
            symbol,
            side.Value.Side,
            side.Value.IsShort,
            execType,
            message.GetChar(Tags.OrdStatus),
            lastQty,
            lastPx,
            currency,
            OptionalDecimal(message, Tags.CumQty),
            OptionalDecimal(message, Tags.LeavesQty),
            OptionalDecimal(message, Tags.OrderQty),
            message.IsSetField(Tags.OrdType) ? message.GetChar(Tags.OrdType) : null,
            OptionalDecimal(message, Tags.Price),
            transactTime,
            venue,
            commission,
            commissionNote,
            securityId,
            securityIdSource,
            sender ?? string.Empty,
            seq,
            possDup));
    }

    private const string InvalidCommission = "invalid";

    /// <summary>
    /// Only an absolute commission (CommType 13=3) is an amount. Per-unit, percentage and other
    /// bases are reported as unknown rather than converted, so absence never reads as zero.
    /// </summary>
    private static (decimal? Amount, string? Note) ReadCommission(Message message, string tradeCurrency)
    {
        if (!message.IsSetField(Tags.Commission))
            return (null, "Commission (12) not reported.");
        if (!TryGetDecimal(message, Tags.Commission, out var amount) || amount < 0m)
            return (null, InvalidCommission);
        var commType = message.IsSetField(Tags.CommType) ? message.GetChar(Tags.CommType) : (char?)null;
        if (TryGetString(message, Tags.CommCurrency, out var commissionCurrency) &&
            !string.Equals(commissionCurrency, tradeCurrency, StringComparison.Ordinal))
            return (null, $"Commission currency (479) '{commissionCurrency}' differs from trade currency '{tradeCurrency}'; no FX conversion is performed.");
        return commType == CommType.ABSOLUTE
            ? (amount, null)
            : (null, $"Commission basis CommType (13) '{commType?.ToString() ?? "absent"}' is not absolute; amount not interpreted.");
    }

    private static string? FirstMissing(FieldMap map, params int[] tags)
    {
        foreach (var tag in tags)
        {
            if (!map.IsSetField(tag))
                return tag.ToString(System.Globalization.CultureInfo.InvariantCulture);
        }
        return null;
    }

    private static bool TryGetString(FieldMap map, int tag, out string? value)
    {
        if (map.IsSetField(tag))
        {
            value = map.GetString(tag);
            return true;
        }
        value = null;
        return false;
    }

    private static bool TryGetDecimal(FieldMap map, int tag, out decimal value)
    {
        value = 0m;
        if (!map.IsSetField(tag))
            return false;
        try
        {
            value = map.GetDecimal(tag);
            return true;
        }
        catch (Exception ex) when (ex is FieldConvertError or FormatException or OverflowException)
        {
            return false;
        }
    }

    private static decimal? OptionalDecimal(FieldMap map, int tag)
        => TryGetDecimal(map, tag, out var value) ? value : null;
}

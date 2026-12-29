using QuickFix;
using QuickFix.Fields;
using Report = QuickFix.FIX44.ExecutionReport;

namespace Meridian.Connectivity.Fix.Tests;

/// <summary>Synthetic FIX 4.4 execution reports. All identifiers are fictitious.</summary>
internal static class FixTestMessages
{
    public const string Account = "DC-ACCT-1";
    public const string Currency = "USD";
    public static readonly DateTime BaseTime = new(2026, 3, 2, 14, 30, 0, DateTimeKind.Utc);

    public static FixDropCopyOptions Options(string? stateDirectory = null, int port = 9876) => new()
    {
        Enabled = true,
        SenderCompId = "MERIDIAN",
        TargetCompId = "BROKER",
        Host = "127.0.0.1",
        Port = port,
        HeartbeatSeconds = 5,
        ReconnectSeconds = 1,
        AccountId = Account,
        AccountCurrency = Currency,
        StateDirectory = stateDirectory ?? Path.Combine(Path.GetTempPath(), "meridian-fix-tests", Guid.NewGuid().ToString("N"))
    };

    public static Report Trade(
        string execId,
        string orderId = "ORD-1",
        char side = Side.BUY,
        decimal lastQty = 100m,
        decimal lastPx = 25.50m,
        decimal cumQty = 100m,
        decimal orderQty = 100m,
        char ordStatus = OrdStatus.FILLED,
        string? account = Account,
        string? currency = Currency,
        DateTime? transactTime = null,
        decimal? commission = 1.25m,
        char? commType = CommType.ABSOLUTE,
        string symbol = "MSFT",
        ulong seq = 2)
    {
        var report = new Report(
            new OrderID(orderId), new ExecID(execId), new ExecType(ExecType.TRADE), new OrdStatus(ordStatus),
            new Symbol(symbol), new Side(side), new LeavesQty(orderQty - cumQty), new CumQty(cumQty), new AvgPx(lastPx));
        report.Set(new LastQty(lastQty));
        report.Set(new LastPx(lastPx));
        report.Set(new OrderQty(orderQty));
        report.Set(new OrdType(OrdType.LIMIT));
        report.Set(new Price(lastPx));
        report.Set(new TransactTime(transactTime ?? BaseTime));
        report.Set(new LastMkt("XNAS"));
        if (account is not null)
            report.Set(new QuickFix.Fields.Account(account));
        if (currency is not null)
            report.Set(new QuickFix.Fields.Currency(currency));
        if (commission is not null)
            report.Set(new Commission(commission.Value));
        if (commType is not null)
            report.Set(new CommType(commType.Value));
        Stamp(report, seq);
        return report;
    }

    public static Report Bust(string execId, string execRefId, string orderId = "ORD-1", char side = Side.BUY, string symbol = "MSFT", ulong seq = 3)
    {
        var report = new Report(
            new OrderID(orderId), new ExecID(execId), new ExecType(ExecType.TRADE_CANCEL), new OrdStatus(OrdStatus.NEW),
            new Symbol(symbol), new Side(side), new LeavesQty(100m), new CumQty(0m), new AvgPx(0m));
        report.Set(new ExecRefID(execRefId));
        report.Set(new TransactTime(BaseTime.AddMinutes(5)));
        report.Set(new QuickFix.Fields.Account(Account));
        Stamp(report, seq);
        return report;
    }

    public static Report Correct(string execId, string execRefId, decimal lastQty, decimal lastPx, string orderId = "ORD-1",
        char side = Side.BUY, string symbol = "MSFT", ulong seq = 4)
    {
        var report = new Report(
            new OrderID(orderId), new ExecID(execId), new ExecType(ExecType.TRADE_CORRECT), new OrdStatus(OrdStatus.FILLED),
            new Symbol(symbol), new Side(side), new LeavesQty(0m), new CumQty(lastQty), new AvgPx(lastPx));
        report.Set(new ExecRefID(execRefId));
        report.Set(new LastQty(lastQty));
        report.Set(new LastPx(lastPx));
        report.Set(new TransactTime(BaseTime.AddMinutes(6)));
        report.Set(new QuickFix.Fields.Account(Account));
        report.Set(new QuickFix.Fields.Currency(Currency));
        Stamp(report, seq);
        return report;
    }

    public static Report Status(string execId, char execType, char ordStatus, string orderId = "ORD-1", ulong seq = 5)
    {
        var report = new Report(
            new OrderID(orderId), new ExecID(execId), new ExecType(execType), new OrdStatus(ordStatus),
            new Symbol("MSFT"), new Side(Side.BUY), new LeavesQty(100m), new CumQty(0m), new AvgPx(0m));
        report.Set(new OrderQty(100m));
        report.Set(new OrdType(OrdType.LIMIT));
        report.Set(new Price(25.50m));
        report.Set(new TransactTime(BaseTime.AddMinutes(-1)));
        report.Set(new QuickFix.Fields.Account(Account));
        Stamp(report, seq);
        return report;
    }

    /// <summary>Header fields QuickFIX/n would stamp on the wire, needed for messages built in-process.</summary>
    public static void Stamp(Message message, ulong seq)
    {
        message.Header.SetField(new BeginString("FIX.4.4"));
        message.Header.SetField(new SenderCompID("BROKER"));
        message.Header.SetField(new TargetCompID("MERIDIAN"));
        message.Header.SetField(new MsgSeqNum(seq));
        message.Header.SetField(new SendingTime(BaseTime));
    }

    /// <summary>Removes headers a live session stamps itself, so a message can be sent via the acceptor.</summary>
    public static T ForWire<T>(T message) where T : Message
    {
        foreach (var tag in new[] { Tags.SenderCompID, Tags.TargetCompID, Tags.MsgSeqNum, Tags.SendingTime })
            message.Header.RemoveField(tag);
        return message;
    }
}

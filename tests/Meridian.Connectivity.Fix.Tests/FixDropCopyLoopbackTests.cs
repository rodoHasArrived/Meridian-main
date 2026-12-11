using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using QuickFix;
using QuickFix.Fields;
using QuickFix.Logger;
using QuickFix.Store;
using Xunit;
using static Meridian.Connectivity.Fix.Tests.FixTestMessages;

namespace Meridian.Connectivity.Fix.Tests;

/// <summary>
/// End-to-end over a real TCP session on loopback: a QuickFIX/n acceptor plays the broker and
/// Meridian's drop-copy initiator connects to it. No external network or credentials are used.
/// </summary>
[Collection("fix-loopback")]
public sealed class FixDropCopyLoopbackTests : IDisposable
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(20);
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "meridian-fix-loopback", Guid.NewGuid().ToString("N"));

    [Fact]
    public async Task ExecutionReports_FlowIntoActivitySnapshot()
    {
        using var broker = TestBroker.Start(_dir);
        var options = Options(Path.Combine(_dir, "meridian"), broker.Port);
        await using var session = new FixDropCopySession(options, NullLoggerFactory.Instance);
        session.Start().Should().BeTrue();
        await Until(() => broker.IsLoggedOn && session.IsLoggedOn);

        broker.Send(Status("E0", ExecType.NEW, OrdStatus.NEW));
        broker.Send(Trade("E1", lastQty: 40m, cumQty: 40m, ordStatus: OrdStatus.PARTIALLY_FILLED));
        broker.Send(Trade("E2", lastQty: 60m, cumQty: 100m));
        broker.Send(Trade("E3", currency: "EUR", orderId: "ORD-9"));
        var source = new FixDropCopyActivitySource(session);
        await Until(() => session.GetStatus().ApplicationMessagesReceived == 4);

        var snapshot = await source.GetActivitySnapshotAsync(FixTestMessages.Account, null, null, CancellationToken.None);
        snapshot.Fills.Select(f => (f.FillId, f.Quantity)).Should().Equal(("E1", 40m), ("E2", 60m));
        snapshot.Orders.Single().FilledQuantity.Should().Be(100m);
        var status = session.GetStatus();
        status.State.Should().Be(FixDropCopySessionState.LoggedOn);
        status.Book.RecentQuarantine.Should().ContainSingle(q => q.ExecId == "E3" && q.Reason.Contains("no FX conversion"));
        status.Engine.Should().Be("QuickFIX/n");
        status.EngineVersion.Should().StartWith("1.14.1");
    }

    [Fact]
    public async Task OutboundApplicationMessages_AreNeverTransmitted()
    {
        using var broker = TestBroker.Start(_dir);
        await using var session = new FixDropCopySession(Options(Path.Combine(_dir, "meridian"), broker.Port), NullLoggerFactory.Instance);
        session.Start();
        await Until(() => broker.IsLoggedOn && session.IsLoggedOn);

        var order = new QuickFix.FIX44.NewOrderSingle(new ClOrdID("SHOULD-NOT-SEND"), new Symbol("MSFT"), new Side(Side.BUY),
            new TransactTime(DateTime.UtcNow), new OrdType(OrdType.MARKET));
        order.Set(new OrderQty(1m));
        var sent = Session.SendToTarget(order, new SessionID("FIX.4.4", "MERIDIAN", "BROKER"));

        sent.Should().BeFalse();
        session.GetStatus().BlockedOutboundApplicationMessages.Should().Be(1);
        // Prove the wire stayed quiet: a heartbeat round trip completes and the broker saw no app message.
        broker.Send(Trade("E1"));
        await Until(() => session.GetStatus().ApplicationMessagesReceived == 1);
        broker.ReceivedApplicationMessages.Should().BeEmpty();
    }

    [Fact]
    public async Task MessagesSentWhileDisconnected_AreRecoveredByResend_WithoutDoubleCounting()
    {
        using var broker = TestBroker.Start(_dir);
        var options = Options(Path.Combine(_dir, "meridian"), broker.Port);

        await using (var first = new FixDropCopySession(options, NullLoggerFactory.Instance))
        {
            first.Start();
            await Until(() => broker.IsLoggedOn && first.IsLoggedOn);
            broker.Send(Trade("E1", orderId: "ORD-1"));
            await Until(() => first.GetStatus().ApplicationMessagesReceived == 1);
            first.Stop();
        }
        await Until(() => !broker.IsLoggedOn);

        // The broker keeps sending while Meridian is down; QuickFIX/n stores and sequences them.
        broker.Send(Trade("E2", orderId: "ORD-2"));
        broker.Send(Bust("E3", "E1", orderId: "ORD-1"));

        await using var second = new FixDropCopySession(options, NullLoggerFactory.Instance);
        second.Start();
        await Until(() => second.GetStatus().Book.Applied >= 3, "gap recovery via ResendRequest");

        var snapshot = await new FixDropCopyActivitySource(second).GetActivitySnapshotAsync(FixTestMessages.Account, null, null, CancellationToken.None);
        snapshot.Fills.Select(f => f.FillId).Should().Equal("E2");
        second.GetStatus().Book.Quarantined.Should().Be(0);
    }

    private static async Task Until(Func<bool> condition, string? what = null)
    {
        var deadline = DateTime.UtcNow + Wait;
        while (!condition())
        {
            if (DateTime.UtcNow > deadline)
                throw new TimeoutException("Condition not met in time: " + (what ?? "session state"));
            await Task.Delay(50);
        }
    }

    public void Dispose()
    {
        try
        { Directory.Delete(_dir, recursive: true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    /// <summary>A minimal QuickFIX/n acceptor acting as the broker's drop-copy endpoint.</summary>
    private sealed class TestBroker : IApplication, IDisposable
    {
        private readonly ThreadedSocketAcceptor _acceptor;
        private readonly SessionID _sessionId = new("FIX.4.4", "BROKER", "MERIDIAN");
        private volatile bool _loggedOn;

        private TestBroker(string dir, int port)
        {
            Port = port;
            var defaults = new SettingsDictionary();
            defaults.SetString("ConnectionType", "acceptor");
            defaults.SetString("FileStorePath", Path.Combine(dir, "broker-store"));
            defaults.SetString("NonStopSession", "Y");
            defaults.SetString("SocketAcceptHost", "127.0.0.1");
            defaults.SetString("SocketAcceptPort", port.ToString(System.Globalization.CultureInfo.InvariantCulture));
            defaults.SetString("UseDataDictionary", "Y");
            defaults.SetString("DataDictionary", FixDropCopyEngine.DefaultDataDictionaryPath);
            defaults.SetString("ResetOnLogon", "N");
            defaults.SetString("ResetOnLogout", "N");
            defaults.SetString("ResetOnDisconnect", "N");
            var settings = new SessionSettings();
            settings.Set(defaults);
            settings.Set(_sessionId, new SettingsDictionary());
            _acceptor = new ThreadedSocketAcceptor(this, new FileStoreFactory(settings), settings, new NullLogFactory(), null);
            _acceptor.Start();
        }

        public int Port { get; }
        public bool IsLoggedOn => _loggedOn;
        public ConcurrentQueue<Message> ReceivedApplicationMessages { get; } = new();

        public static TestBroker Start(string dir)
        {
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            var port = ((IPEndPoint)listener.LocalEndpoint).Port;
            listener.Stop();
            return new TestBroker(dir, port);
        }

        public void Send(Message message) => Session.SendToTarget(ForWire(message), _sessionId);

        public void ToAdmin(Message message, SessionID sessionId) { }
        public void FromAdmin(Message message, SessionID sessionId) { }
        public void ToApp(Message message, SessionID sessionId) { }
        public void FromApp(Message message, SessionID sessionId) => ReceivedApplicationMessages.Enqueue(message);
        public void OnCreate(SessionID sessionId) { }
        public void OnLogout(SessionID sessionId) => _loggedOn = false;
        public void OnLogon(SessionID sessionId) => _loggedOn = true;

        public void Dispose()
        {
            _acceptor.Stop(true);
            _acceptor.Dispose();
        }
    }
}

[CollectionDefinition("fix-loopback", DisableParallelization = true)]
public sealed class FixLoopbackCollection;

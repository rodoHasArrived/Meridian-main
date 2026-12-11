using QuickFix;
using QuickFix.Fields;

namespace Meridian.Connectivity.Fix;

/// <summary>
/// QuickFIX/n application callbacks for the drop-copy session. The read-only guarantee lives in
/// <see cref="ToApp"/>: every outbound application message (orders, cancels, requests) is refused
/// with <see cref="DoNotSend"/>, which QuickFIX/n honours by not transmitting it.
/// </summary>
internal sealed class FixDropCopyApplication : IApplication
{
    private readonly FixDropCopyEngine _engine;
    private readonly FixDropCopyOptions _options;
    private readonly FixDropCopySessionTracker _tracker;

    public FixDropCopyApplication(FixDropCopyEngine engine, FixDropCopyOptions options, FixDropCopySessionTracker tracker)
    {
        _engine = engine;
        _options = options;
        _tracker = tracker;
    }

    public void ToAdmin(Message message, SessionID sessionId)
    {
        if (message.Header.GetString(Tags.MsgType) != MsgType.LOGON)
            return;
        if (!string.IsNullOrEmpty(_options.Username))
            message.SetField(new Username(_options.Username));
        if (!string.IsNullOrEmpty(_options.Password))
            message.SetField(new Password(_options.Password));
    }

    public void FromAdmin(Message message, SessionID sessionId)
    {
    }

    public void ToApp(Message message, SessionID sessionId)
    {
        _engine.RecordBlockedOutbound(message);
        throw new DoNotSend();
    }

    public void FromApp(Message message, SessionID sessionId) => _engine.OnApplicationMessage(message);

    public void OnCreate(SessionID sessionId) => _tracker.OnCreate(sessionId.ToString());

    public void OnLogout(SessionID sessionId) => _tracker.OnLogout();

    public void OnLogon(SessionID sessionId) => _tracker.OnLogon();
}

/// <summary>Thread-safe session lifecycle bookkeeping.</summary>
internal sealed class FixDropCopySessionTracker(TimeProvider time)
{
    private readonly object _gate = new();

    public string? SessionId { get; private set; }
    public FixDropCopySessionState State { get; private set; } = FixDropCopySessionState.Starting;
    public DateTimeOffset? LastLogonUtc { get; private set; }
    public DateTimeOffset? LastLogoutUtc { get; private set; }
    public string? Fault { get; private set; }

    public void OnCreate(string sessionId)
    {
        lock (_gate)
            SessionId = sessionId;
    }

    public void OnLogon()
    {
        lock (_gate)
        {
            State = FixDropCopySessionState.LoggedOn;
            LastLogonUtc = time.GetUtcNow();
        }
    }

    public void OnLogout()
    {
        lock (_gate)
        {
            if (State == FixDropCopySessionState.LoggedOn)
                LastLogoutUtc = time.GetUtcNow();
            if (State != FixDropCopySessionState.Stopped)
                State = FixDropCopySessionState.Disconnected;
        }
    }

    public void SetState(FixDropCopySessionState state, string? fault = null)
    {
        lock (_gate)
        {
            State = state;
            if (fault is not null)
                Fault = fault;
        }
    }
}

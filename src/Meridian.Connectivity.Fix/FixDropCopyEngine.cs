using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;
using QuickFix;
using QuickFix.Fields;
using DD = QuickFix.DataDictionary.DataDictionary;

namespace Meridian.Connectivity.Fix;

/// <summary>
/// Receives application messages from the QuickFIX/n session, journals them, applies admission
/// rules and projects them into the <see cref="FixDropCopyBook"/>. Also replays the journal on
/// start-up so that a restart reproduces exactly the same book.
/// </summary>
public sealed class FixDropCopyEngine : IDisposable
{
    public const string EngineName = "QuickFIX/n";
    public const string EngineLicense = "QuickFIX Software License 1.0";
    public const string ReadOnlyGuarantee =
        "Application messages to the counterparty are refused (QuickFix.DoNotSend) before they reach the wire; only session-level administration is sent.";

    private readonly object _gate = new();
    private readonly FixDropCopyOptions _options;
    private readonly FixExecutionReportAdmission _admission;
    private readonly FixDropCopyJournal _journal;
    private readonly DD? _dictionary;
    private readonly TimeProvider _time;
    private readonly ILogger _logger;
    private readonly ConcurrentDictionary<string, long> _ignored = new(StringComparer.Ordinal);
    private long _received;
    private long _blockedOutbound;
    private bool _tornTail;
    private string? _fault;

    public FixDropCopyEngine(
        FixDropCopyOptions options,
        ILogger logger,
        TimeProvider? timeProvider = null,
        string? dataDictionaryPath = null)
    {
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _time = timeProvider ?? TimeProvider.System;
        _admission = new FixExecutionReportAdmission(options);
        _journal = new FixDropCopyJournal(System.IO.Path.Combine(options.StateDirectory, "journal", "execution-reports.jsonl"));
        var ddPath = dataDictionaryPath ?? DefaultDataDictionaryPath;
        _dictionary = File.Exists(ddPath) ? new DD(ddPath) : null;
    }

    /// <summary>FIX44.xml copied from the QuickFIXn.FIX44 package beside this assembly.</summary>
    public static string DefaultDataDictionaryPath => System.IO.Path.Combine(AppContext.BaseDirectory, "FIX44.xml");

    public string DataDictionaryPath => _dictionary is null ? string.Empty : DefaultDataDictionaryPath;

    public FixDropCopyBook Book { get; } = new();

    public string JournalPath => _journal.Path;

    public string? Fault
    {
        get { lock (_gate) return _fault; }
    }

    public DateTimeOffset? LastApplicationMessageUtc { get; private set; }

    /// <summary>Rebuilds the book from the journal. Fails closed on a corrupt journal.</summary>
    public int Replay()
    {
        lock (_gate)
        {
            IReadOnlyList<FixJournalEntry> entries;
            try
            {
                entries = _journal.ReadAll(out _tornTail);
            }
            catch (InvalidDataException ex)
            {
                _fault = ex.Message;
                throw;
            }
            if (_tornTail)
                _logger.LogWarning("FIX drop-copy journal {JournalPath} ended with an interrupted append; it was discarded", _journal.Path);
            foreach (var entry in entries)
            {
                Message message;
                try
                {
                    message = _dictionary is null
                        ? new Message(entry.Raw, validate: false)
                        : new Message(entry.Raw, _dictionary, _dictionary, validate: false);
                }
                catch (Exception ex) when (ex is InvalidMessage or FieldNotFoundException or MessageParseError)
                {
                    _fault = "FIX drop-copy journal contains an unparseable message; refusing to rebuild a partial book.";
                    throw new InvalidDataException(_fault, ex);
                }
                ApplyLocked(message, entry.ReceivedAtUtc);
            }
            return entries.Count;
        }
    }

    /// <summary>Called for every inbound application message. Journals first, then applies.</summary>
    public void OnApplicationMessage(Message message)
    {
        ArgumentNullException.ThrowIfNull(message);
        var receivedAt = _time.GetUtcNow();
        lock (_gate)
        {
            if (_fault is not null)
                throw new InvalidOperationException("FIX drop-copy engine is faulted: " + _fault);
            try
            {
                _journal.Append(new FixJournalEntry(receivedAt, message.ConstructString()));
            }
            catch (IOException ex)
            {
                _fault = "Journal append failed: " + ex.Message;
                _logger.LogError(ex, "FIX drop-copy journal append failed; the message will be redelivered after recovery");
                // Throwing prevents QuickFIX/n from advancing the inbound sequence number.
                throw;
            }
            ApplyLocked(message, receivedAt);
            Interlocked.Increment(ref _received);
            LastApplicationMessageUtc = receivedAt;
        }
    }

    /// <summary>Called when anything tries to send an application message; always refused.</summary>
    public void RecordBlockedOutbound(Message message)
    {
        Interlocked.Increment(ref _blockedOutbound);
        var msgType = message.Header.IsSetField(Tags.MsgType) ? message.Header.GetString(Tags.MsgType) : "?";
        _logger.LogWarning("Refused outbound FIX application message {MsgType} on read-only drop-copy session", msgType);
    }

    public FixDropCopyStatus BuildStatus(
        FixDropCopySessionState state,
        string? sessionId,
        DateTimeOffset? lastLogon,
        DateTimeOffset? lastLogout,
        string? sessionFault)
    {
        var fault = Fault ?? sessionFault;
        return new FixDropCopyStatus(
            _options.ProviderId,
            _options.DisplayName,
            fault is not null ? FixDropCopySessionState.Faulted : state,
            [],
            EngineName,
            typeof(Message).Assembly.GetName().Version?.ToString() ?? "unknown",
            EngineLicense,
            sessionId,
            _options.AccountId,
            _options.AccountCurrency,
            lastLogon,
            lastLogout,
            LastApplicationMessageUtc,
            Interlocked.Read(ref _received),
            Interlocked.Read(ref _blockedOutbound),
            new Dictionary<string, long>(_ignored, StringComparer.Ordinal),
            Book.GetCounts(),
            _tornTail,
            fault,
            ReadOnlyGuarantee);
    }

    private void ApplyLocked(Message message, DateTimeOffset receivedAt)
    {
        var msgType = message.Header.IsSetField(Tags.MsgType) ? message.Header.GetString(Tags.MsgType) : "?";
        if (msgType != MsgType.EXECUTION_REPORT)
        {
            _ignored.AddOrUpdate(msgType, 1, static (_, n) => n + 1);
            return;
        }
        var admission = _admission.Admit(message, receivedAt);
        if (!admission.IsAdmitted)
        {
            var execId = message.IsSetField(Tags.ExecID) ? message.GetString(Tags.ExecID) : null;
            var seq = message.Header.IsSetField(Tags.MsgSeqNum) ? message.Header.GetULong(Tags.MsgSeqNum) : 0UL;
            Book.Quarantine(receivedAt, execId, seq, admission.RejectionReason!);
            _logger.LogWarning("Quarantined FIX execution report {ExecId}: {Reason}", execId, admission.RejectionReason);
            return;
        }
        var outcome = Book.Apply(admission.Record!, receivedAt);
        if (outcome is FixBookOutcome.ConflictingDuplicate or FixBookOutcome.ReferenceNotEffective)
            _logger.LogWarning("FIX execution report {ExecId} was not applied: {Outcome}", admission.Record!.ExecId, outcome);
    }

    public void Dispose() => _journal.Dispose();
}

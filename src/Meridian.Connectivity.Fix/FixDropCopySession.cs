using System.Globalization;
using Microsoft.Extensions.Logging;
using QuickFix;
using QuickFix.Store;
using QuickFix.Transport;

namespace Meridian.Connectivity.Fix;

/// <summary>
/// Owns the QuickFIX/n <see cref="SocketInitiator"/> for one read-only drop-copy session.
/// Start never throws for configuration or engine problems: the failure is reported through
/// <see cref="GetStatus"/> and the rest of Meridian keeps working.
/// </summary>
public sealed class FixDropCopySession : IDisposable, IAsyncDisposable
{
    private readonly FixDropCopyOptions _options;
    private readonly ILoggerFactory _loggerFactory;
    private readonly ILogger _logger;
    private readonly FixDropCopySessionTracker _tracker;
    private readonly IReadOnlyList<string> _configurationErrors;
    private readonly object _gate = new();
    private SocketInitiator? _initiator;

    public FixDropCopySession(FixDropCopyOptions options, ILoggerFactory loggerFactory, TimeProvider? timeProvider = null)
    {
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _loggerFactory = loggerFactory ?? throw new ArgumentNullException(nameof(loggerFactory));
        _logger = loggerFactory.CreateLogger<FixDropCopySession>();
        var time = timeProvider ?? TimeProvider.System;
        _tracker = new FixDropCopySessionTracker(time);
        _configurationErrors = options.Validate();
        if (_configurationErrors.Count == 0)
        {
            Engine = new FixDropCopyEngine(options, _logger, time);
        }
        else
        {
            _tracker.SetState(FixDropCopySessionState.NotConfigured);
        }
    }

    /// <summary>Null when the configuration is invalid.</summary>
    public FixDropCopyEngine? Engine { get; }

    public FixDropCopyOptions Options => _options;

    public bool IsLoggedOn => _tracker.State == FixDropCopySessionState.LoggedOn;

    /// <summary>Replays the journal and starts the initiator. Returns false (with status) on failure.</summary>
    public bool Start()
    {
        if (Engine is null)
            return false;
        lock (_gate)
        {
            if (_initiator is not null)
                return true;
            try
            {
                var replayed = Engine.Replay();
                _logger.LogInformation("FIX drop-copy replayed {Count} journaled messages", replayed);
                var settings = BuildSettings(_options, Engine.DataDictionaryPath);
                var application = new FixDropCopyApplication(Engine, _options, _tracker);
                _initiator = new SocketInitiator(application, new FileStoreFactory(settings), settings, _loggerFactory, null);
                _tracker.SetState(FixDropCopySessionState.Starting);
                _initiator.Start();
                return true;
            }
            catch (Exception ex) when (ex is ConfigError or InvalidDataException or IOException or UnauthorizedAccessException or ArgumentException)
            {
                _logger.LogError(ex, "FIX drop-copy session could not start");
                _tracker.SetState(FixDropCopySessionState.Faulted, ex.Message);
                _initiator?.Dispose();
                _initiator = null;
                return false;
            }
        }
    }

    public void Stop()
    {
        lock (_gate)
        {
            if (_initiator is null)
                return;
            _initiator.Stop(force: false);
            _initiator.Dispose();
            _initiator = null;
            _tracker.SetState(FixDropCopySessionState.Stopped);
        }
    }

    public FixDropCopyStatus GetStatus()
    {
        if (Engine is null)
        {
            return new FixDropCopyStatus(_options.ProviderId, _options.DisplayName, FixDropCopySessionState.NotConfigured,
                _configurationErrors, FixDropCopyEngine.EngineName,
                typeof(Message).Assembly.GetName().Version?.ToString() ?? "unknown", FixDropCopyEngine.EngineLicense,
                null, _options.AccountId, _options.AccountCurrency, null, null, null, 0, 0,
                new Dictionary<string, long>(), new FixDropCopyBookCounts(0, 0, 0, 0, 0, []), false, null,
                FixDropCopyEngine.ReadOnlyGuarantee);
        }
        return Engine.BuildStatus(_tracker.State, _tracker.SessionId, _tracker.LastLogonUtc, _tracker.LastLogoutUtc, _tracker.Fault);
    }

    internal static SessionSettings BuildSettings(FixDropCopyOptions options, string dataDictionaryPath)
    {
        var storeDir = Path.Combine(options.StateDirectory, "store");
        Directory.CreateDirectory(storeDir);
        var defaults = new SettingsDictionary();
        defaults.SetString("ConnectionType", "initiator");
        defaults.SetString("FileStorePath", storeDir);
        defaults.SetString("NonStopSession", "Y");
        defaults.SetString("HeartBtInt", options.HeartbeatSeconds.ToString(CultureInfo.InvariantCulture));
        defaults.SetString("ReconnectInterval", options.ReconnectSeconds.ToString(CultureInfo.InvariantCulture));
        defaults.SetString("ResetOnLogon", options.ResetSequenceOnLogon ? "Y" : "N");
        defaults.SetString("ResetOnLogout", "N");
        defaults.SetString("ResetOnDisconnect", "N");
        defaults.SetString("PersistMessages", "Y");
        if (dataDictionaryPath.Length > 0)
        {
            defaults.SetString("UseDataDictionary", "Y");
            defaults.SetString("DataDictionary", dataDictionaryPath);
            // Brokers commonly add custom tags; structure and required fields are still validated.
            defaults.SetString("ValidateUserDefinedFields", "N");
            defaults.SetString("AllowUnknownMsgFields", "Y");
        }
        else
        {
            defaults.SetString("UseDataDictionary", "N");
        }

        var settings = new SessionSettings();
        settings.Set(defaults);
        var sessionId = new SessionID(options.BeginString, options.SenderCompId, options.TargetCompId);
        var session = new SettingsDictionary();
        session.SetString("SocketConnectHost", options.Host);
        session.SetString("SocketConnectPort", options.Port.ToString(CultureInfo.InvariantCulture));
        settings.Set(sessionId, session);
        return settings;
    }

    public void Dispose()
    {
        Stop();
        Engine?.Dispose();
    }

    public ValueTask DisposeAsync()
    {
        Dispose();
        return ValueTask.CompletedTask;
    }
}

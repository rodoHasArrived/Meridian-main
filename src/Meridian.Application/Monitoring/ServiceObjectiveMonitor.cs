using System.Globalization;
using Meridian.Contracts.Workstation;
using Meridian.Core.Monitoring.Core;
using Meridian.Platform.Monitoring.Core;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Meridian.Application.Monitoring;

/// <summary>
/// Evaluates every registered service objective on a timer and publishes an alert when a violation
/// has lasted as long as the linked alert rule requires. One violation raises one alert; a second
/// message follows when it ends or can no longer be measured. Observes only: it never changes
/// ingestion, storage or trading behaviour.
/// </summary>
public sealed class ServiceObjectiveMonitor : BackgroundService
{
    internal const string AlertSource = "Service objectives";
    internal static readonly TimeSpan EvaluationInterval = TimeSpan.FromSeconds(30);

    private readonly IServiceObjectiveReader _reader;
    private readonly IAlertDispatcher _dispatcher;
    private readonly TimeProvider _time;
    private readonly ILogger<ServiceObjectiveMonitor> _logger;
    private readonly SloDefinitionRegistry _objectives = SloDefinitionRegistry.Instance;
    private readonly AlertRunbookRegistry _runbooks = AlertRunbookRegistry.Instance;
    private readonly Lock _gate = new();
    private readonly Dictionary<string, Violation> _violations = new(StringComparer.Ordinal);
    private ServiceObjectiveBoardDto _board;

    public ServiceObjectiveMonitor(
        IServiceObjectiveReader reader,
        IAlertDispatcher dispatcher,
        TimeProvider time,
        ILogger<ServiceObjectiveMonitor> logger)
    {
        _reader = reader;
        _dispatcher = dispatcher;
        _time = time;
        _logger = logger;
        _board = new ServiceObjectiveBoardDto(
            null,
            _objectives.GetAll()
                .Select(definition => Describe(definition, ServiceObjectiveReading.Missing("Not evaluated yet."), null))
                .ToArray());
    }

    /// <summary>The result of the last evaluation.</summary>
    public ServiceObjectiveBoardDto GetBoard() => Volatile.Read(ref _board);

    /// <inheritdoc />
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(EvaluationInterval, _time);
        try
        {
            do
            {
                try
                {
                    Evaluate();
                }
                catch (Exception ex)
                {
                    // One bad reading must not end the alerting loop for the rest of the process.
                    _logger.LogError(ex, "Service objective evaluation failed; the previous results stay in place until the next pass");
                }
            }
            while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false));
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
    }

    /// <summary>Runs one evaluation pass.</summary>
    internal void Evaluate()
    {
        var alerts = new List<MonitoringAlert>();
        lock (_gate)
        {
            var now = _time.GetUtcNow();
            var readings = _reader.Read(now);
            var results = new List<ServiceObjectiveDto>();
            foreach (var definition in _objectives.GetAll())
            {
                var reading = readings.TryGetValue(definition.Id, out var found)
                    ? found
                    : ServiceObjectiveReading.Missing("This service does not measure this objective.");
                results.Add(Describe(definition, reading, Track(definition, reading, now, alerts)));
            }

            Volatile.Write(ref _board, new ServiceObjectiveBoardDto(now, results));
        }

        // Outside the lock: subscribers run on this thread.
        foreach (var alert in alerts)
        {
            _dispatcher.Publish(alert);
        }
    }

    private Violation? Track(
        SloDefinition definition,
        ServiceObjectiveReading reading,
        DateTimeOffset now,
        List<MonitoringAlert> alerts)
    {
        _violations.TryGetValue(definition.Id, out var violation);
        if (reading.Value is { } value && StateOf(definition, reading) == ServiceObjectiveStates.Violation)
        {
            violation ??= new Violation(now, AlertRaised: false);
            if (!violation.AlertRaised && now - violation.Since >= definition.AlertAfter)
            {
                violation = violation with { AlertRaised = true };
                alerts.Add(Raise(definition, value, violation.Since, now));
            }

            _violations[definition.Id] = violation;
            return violation;
        }

        if (violation is not null)
        {
            _violations.Remove(definition.Id);
            if (violation.AlertRaised)
            {
                alerts.Add(Close(definition, reading, violation.Since, now));
            }
        }

        return null;
    }

    private MonitoringAlert Raise(SloDefinition definition, double value, DateTimeOffset since, DateTimeOffset now)
    {
        var runbook = _runbooks.GetByAlertName(definition.AlertRuleName);
        var severity = string.Equals(runbook?.Severity, "critical", StringComparison.OrdinalIgnoreCase)
            ? AlertSeverity.Critical
            : AlertSeverity.Warning;
        var message = $"Reading {Format(value, definition.Unit)}; the critical limit is {Format(definition.CriticalThreshold, definition.Unit)}. "
            + $"Past the limit since {since.UtcDateTime.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture)} UTC.";
        if (runbook?.ImmediateActions.FirstOrDefault() is { Length: > 0 } firstAction)
        {
            message += $" First step: {firstAction}";
        }

        return new MonitoringAlert(
            AlertId(definition, since, "raised"), severity, CategoryOf(definition.Subsystem), AlertSource,
            $"{definition.Name} is past its critical limit", message, now, ContextOf(definition));
    }

    private static MonitoringAlert Close(SloDefinition definition, ServiceObjectiveReading reading, DateTimeOffset since, DateTimeOffset now)
    {
        // Losing the reading is not recovery, so the two endings are worded differently.
        var (title, message) = reading.Value is { } value
            ? ($"{definition.Name} is back inside its critical limit", $"Reading {Format(value, definition.Unit)}.")
            : ($"{definition.Name} can no longer be measured", $"{reading.NotMeasuredReason} The earlier problem is not confirmed fixed.");
        return new MonitoringAlert(
            AlertId(definition, since, reading.Value is null ? "unmeasured" : "recovered"), AlertSeverity.Info, CategoryOf(definition.Subsystem), AlertSource,
            title, message, now, ContextOf(definition));
    }

    private ServiceObjectiveDto Describe(SloDefinition definition, ServiceObjectiveReading reading, Violation? violation) =>
        new(definition.Id,
            definition.Name,
            definition.Description,
            StateOf(definition, reading),
            reading.Value,
            definition.TargetValue,
            definition.CriticalThreshold,
            definition.Unit,
            reading.NotMeasuredReason,
            violation?.Since,
            violation?.AlertRaised ?? false,
            (int)definition.AlertAfter.TotalSeconds,
            definition.RunbookSection,
            _runbooks.GetByAlertName(definition.AlertRuleName)?.ImmediateActions ?? []);

    private string StateOf(SloDefinition definition, ServiceObjectiveReading reading) =>
        reading.Value is not { } value
            ? ServiceObjectiveStates.NotMeasured
            : _objectives.Evaluate(definition.Id, value).State switch
            {
                SloComplianceState.Healthy => ServiceObjectiveStates.Healthy,
                SloComplianceState.Warning => ServiceObjectiveStates.Warning,
                SloComplianceState.Violation => ServiceObjectiveStates.Violation,
                _ => ServiceObjectiveStates.NotMeasured
            };

    private static string AlertId(SloDefinition definition, DateTimeOffset since, string phase) =>
        string.Create(CultureInfo.InvariantCulture, $"{definition.Id}:{since.ToUnixTimeSeconds()}:{phase}");

    private static Dictionary<string, object> ContextOf(SloDefinition definition) => new(StringComparer.Ordinal)
    {
        ["objectiveId"] = definition.Id,
        ["alertRule"] = definition.AlertRuleName,
        ["runbook"] = definition.RunbookSection
    };

    private static string Format(double value, string unit) => unit switch
    {
        "microseconds" => string.Create(CultureInfo.InvariantCulture, $"{value / 1000:0.##} ms"),
        "milliseconds" => string.Create(CultureInfo.InvariantCulture, $"{value / 1000:0.#} s"),
        "percent" => string.Create(CultureInfo.InvariantCulture, $"{value:0.##}%"),
        _ => value.ToString("0.###", CultureInfo.InvariantCulture)
    };

    private static AlertCategory CategoryOf(SloSubsystem subsystem) => subsystem switch
    {
        SloSubsystem.Ingestion => AlertCategory.Performance,
        SloSubsystem.Storage => AlertCategory.Storage,
        SloSubsystem.ProviderConnectivity => AlertCategory.Provider,
        SloSubsystem.Availability => AlertCategory.SystemResources,
        _ => AlertCategory.DataQuality
    };

    private sealed record Violation(DateTimeOffset Since, bool AlertRaised);
}

/// <summary>Registers in-process alerting.</summary>
public static class ServiceObjectiveMonitoringServiceCollectionExtensions
{
    /// <summary>
    /// Adds the alert dispatcher and the loop that evaluates the service objectives. Safe to call from
    /// more than one composition path: the loop is hosted once.
    /// </summary>
    public static IServiceCollection AddServiceObjectiveMonitoring(this IServiceCollection services)
    {
        if (services.Any(static descriptor => descriptor.ServiceType == typeof(ServiceObjectiveMonitor)))
        {
            return services;
        }

        services.TryAddSingleton<IAlertDispatcher>(static sp => new AlertDispatcher(log: sp.GetService<ILogger<AlertDispatcher>>()));
        services.TryAddSingleton<IServiceObjectiveReader, ProcessServiceObjectiveReader>();
        services.AddSingleton(static sp => new ServiceObjectiveMonitor(
            sp.GetRequiredService<IServiceObjectiveReader>(),
            sp.GetRequiredService<IAlertDispatcher>(),
            sp.GetService<TimeProvider>() ?? TimeProvider.System,
            sp.GetRequiredService<ILogger<ServiceObjectiveMonitor>>()));
        services.AddHostedService(static sp => sp.GetRequiredService<ServiceObjectiveMonitor>());
        return services;
    }
}

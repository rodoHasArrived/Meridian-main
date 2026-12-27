using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using Meridian.Core.Config;
using Meridian.Infrastructure.Adapters.Core;
using Meridian.ProviderSdk;
using Meridian.ProviderSdk.Declarative;
using Serilog;

namespace Meridian.Infrastructure.Adapters.Declarative;

/// <summary>Resolves a connector secret reference to its value at construction time.</summary>
public interface IDeclarativeConnectorSecretResolver
{
    /// <summary>Returns the secret, or null when it is not configured.</summary>
    string? Resolve(string secretReference);

    /// <summary>Where an operator supplies the secret; shown in diagnostics instead of the value.</summary>
    string Describe(string secretReference);
}

/// <summary>
/// Reads secrets from <c>MERIDIAN_CONNECTOR_SECRET__&lt;REFERENCE&gt;</c>, where the reference is
/// upper-cased and '.' and '-' become '_'. For example <c>acme-api-key</c> is read from
/// <c>MERIDIAN_CONNECTOR_SECRET__ACME_API_KEY</c>.
/// </summary>
public sealed class EnvironmentDeclarativeConnectorSecretResolver : IDeclarativeConnectorSecretResolver
{
    /// <summary>Environment-variable prefix.</summary>
    public const string Prefix = "MERIDIAN_CONNECTOR_SECRET__";

    /// <inheritdoc />
    public string? Resolve(string secretReference)
    {
        var value = Environment.GetEnvironmentVariable(Describe(secretReference));
        return string.IsNullOrWhiteSpace(value) ? null : value;
    }

    /// <inheritdoc />
    public string Describe(string secretReference)
        => Prefix + secretReference.ToUpperInvariant().Replace('.', '_').Replace('-', '_');
}

/// <summary>A configured, validated provider instance that has not been activated (no connection, no secret read).</summary>
/// <param name="Config">Instance configuration as registered.</param>
/// <param name="Spec">Validated definition with instance overrides applied.</param>
/// <param name="Provenance">Identity and revisions every acquisition carries.</param>
/// <param name="SecretReference">Name of the secret the instance uses, when it authenticates.</param>
/// <param name="Definition">Credential-free canonical definition export; its digest is the definition revision.</param>
/// <param name="InstrumentMap">Validated, effective-dated instrument identity for this instance.</param>
/// <param name="PermittedUses">Uses the operator entitled this instance for; null when undeclared.</param>
public sealed record DeclarativeConnectorInstanceDescriptor(
    DeclarativeConnectorInstanceConfig Config,
    DeclarativeConnectorSpec Spec,
    DeclarativeConnectorProvenance Provenance,
    string? SecretReference,
    string Definition,
    DeclarativeInstrumentMap? InstrumentMap = null,
    IReadOnlyList<HistoricalDataUse>? PermittedUses = null)
{
    /// <summary>Canonical instrument-identity and entitlement settings folded into the instance revision; null for defaults.</summary>
    public string? InstanceSettings => DeclarativeConnectorEvidence.ComputeInstanceSettings(
        InstrumentMap, PermittedUses?.Select(static u => u.ToString()));

    /// <summary>The durable revision record for this instance, retained before its first acquisition.</summary>
    public DeclarativeConnectorRevisionRecord ToRevisionRecord(DateTimeOffset retainedAtUtc)
        => new(Provenance.InstanceRevision, Provenance.InstanceId, Provenance.ConnectorId, Provenance.ConnectorVersion,
            Provenance.DefinitionRevision, Definition, Spec.BaseUri.AbsoluteUri, Provenance.Environment, SecretReference,
            Config.Priority, Config.AllowPrivateNetwork, Provenance.PriceBasis, Provenance.Currency, retainedAtUtc, InstanceSettings);

    /// <summary>
    /// What source resolution knows about this instance without contacting it.
    /// <paramref name="activated"/> is false when the instance is registered but could not be activated.
    /// </summary>
    public HistoricalSourceCandidate ToSourceCandidate(bool activated = true, string? inactiveDetail = null)
        => new(Provenance.InstanceId, "declarative", activated ? "active" : "inactive", Config.Priority,
            Provenance.PriceBasis, Provenance.Currency, Spec.Markets, PermittedUses, InstrumentMap ?? DeclarativeInstrumentMap.PassThrough,
            activated ? null : inactiveDetail);
}

/// <summary>An instance that could not be registered or activated, with actionable diagnostics.</summary>
public sealed record DeclarativeConnectorInstanceFailure(
    string InstanceId,
    string? DefinitionPath,
    IReadOnlyList<DeclarativeConnectorDiagnostic> Diagnostics);

/// <summary>Result of discovering declarative provider instances from configuration.</summary>
public sealed record DeclarativeConnectorDiscoveryReport(
    IReadOnlyList<DeclarativeConnectorInstanceDescriptor> Instances,
    IReadOnlyList<DeclarativeConnectorInstanceFailure> Failures,
    IReadOnlyList<string> DisabledInstanceIds)
{
    /// <summary>An empty report.</summary>
    public static DeclarativeConnectorDiscoveryReport Empty { get; } = new([], [], []);
}

/// <summary>
/// Host-owned runtime for declarative connectors: discovery from configuration, activation into
/// <see cref="DeclarativeHistoricalDataProvider"/> instances, and the resources instances share —
/// one pooled HTTP handler per provider type, one concurrency gate per provider type and host, and
/// request budgets shared by credential or provider according to each definition.
/// </summary>
/// <remarks>
/// Discovery reads and validates definitions only; it opens no connection and reads no secret,
/// so hundreds of instances can be registered cheaply. Activation reads the instance's secret
/// and constructs the provider; connections open on the first request.
/// </remarks>
public sealed class DeclarativeConnectorRuntime : IDisposable
{
    private readonly IDeclarativeConnectorSecretResolver _secrets;
    private readonly Func<bool, HttpMessageHandler> _handlerFactory;
    private readonly RateLimiterRegistry _quotas;
    private readonly TimeProvider _time;
    private readonly bool _enableResilience;
    private readonly IDeclarativeConnectorEvidenceStore? _evidence;
    private readonly IDeclarativeInstrumentWindowSource? _instrumentWindows;
    internal IDeclarativeInstrumentWindowSource? InstrumentWindows => _instrumentWindows;
    private readonly ConcurrentDictionary<string, HttpMessageHandler> _handlers = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _gates = new(StringComparer.Ordinal);
    private bool _disposed;

    /// <summary>Process-wide runtime used when the host registers none.</summary>
    public static DeclarativeConnectorRuntime Shared { get; } = new();

    /// <param name="secrets">Secret resolver; defaults to environment variables.</param>
    /// <param name="handlerFactory">Creates the pooled handler for a provider type; the argument is the private-network permission.</param>
    /// <param name="quotas">Registry for shared request budgets; the runtime creates its own when omitted.</param>
    /// <param name="timeProvider">Clock for budgets and evidence timestamps.</param>
    /// <param name="enableResilience">Whether providers retry transient HTTP failures.</param>
    /// <param name="instrumentWindows">
    /// External identifier windows (for example Security Master) for instances whose
    /// <c>InstrumentSource</c> is <c>securityMaster</c>. Such instances are not activated without one.
    /// </param>
    /// <param name="evidence">
    /// Durable store for configuration revisions and acquisition receipts. Without one, evidence
    /// is kept in memory only (<see cref="DeclarativeHistoricalDataProvider.LastAcquisition"/>).
    /// </param>
    public DeclarativeConnectorRuntime(
        IDeclarativeConnectorSecretResolver? secrets = null,
        Func<bool, HttpMessageHandler>? handlerFactory = null,
        RateLimiterRegistry? quotas = null,
        TimeProvider? timeProvider = null,
        bool enableResilience = true,
        IDeclarativeConnectorEvidenceStore? evidence = null,
        IDeclarativeInstrumentWindowSource? instrumentWindows = null)
    {
        _evidence = evidence;
        _instrumentWindows = instrumentWindows;
        _secrets = secrets ?? new EnvironmentDeclarativeConnectorSecretResolver();
        _handlerFactory = handlerFactory ?? CreateGuardedHandler;
        _time = timeProvider ?? TimeProvider.System;
        _quotas = quotas ?? new RateLimiterRegistry(timeProvider: _time);
        _enableResilience = enableResilience;
    }

    /// <summary>Whether activated instances retain revisions and receipts durably.</summary>
    public bool RetainsEvidence => _evidence is not null;

    /// <summary>Where an operator supplies a secret, for diagnostics. Never the value.</summary>
    public string DescribeSecret(string secretReference) => _secrets.Describe(secretReference);

    /// <summary>
    /// Validates configured instances and their definitions without activating any of them.
    /// Duplicate instance IDs are all rejected so an ambiguous identity is never silently resolved.
    /// </summary>
    public DeclarativeConnectorDiscoveryReport Discover(
        IEnumerable<DeclarativeConnectorInstanceConfig>? instances,
        Func<string, string>? readDefinition = null)
    {
        if (instances is null)
            return DeclarativeConnectorDiscoveryReport.Empty;

        readDefinition ??= File.ReadAllText;
        var configured = instances.Where(static i => i is not null).ToList();
        var duplicates = configured
            .GroupBy(static i => (i.InstanceId ?? string.Empty).Trim(), StringComparer.OrdinalIgnoreCase)
            .Where(static g => g.Count() > 1)
            .Select(static g => g.Key)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var definitions = new Dictionary<string, (string? Json, string? Error)>(StringComparer.Ordinal);
        var found = new List<DeclarativeConnectorInstanceDescriptor>();
        var failures = new List<DeclarativeConnectorInstanceFailure>();
        var disabled = new List<string>();

        foreach (var instance in configured)
        {
            var id = (instance.InstanceId ?? string.Empty).Trim();
            var diagnostics = new List<DeclarativeConnectorDiagnostic>();
            DeclarativeConnectorDocument.ValidateIdentifier(id, "instanceId", diagnostics);
            if (duplicates.Contains(id))
                diagnostics.Add(new("instanceId", "duplicate-instance",
                    $"Instance ID '{id}' is configured more than once. Every instance must have its own identity; none of the duplicates is registered."));
            if (diagnostics.Count > 0)
            {
                failures.Add(new(id, instance.DefinitionPath, diagnostics));
                continue;
            }

            if (!instance.Enabled)
            {
                disabled.Add(id);
                continue;
            }

            if (string.IsNullOrWhiteSpace(instance.DefinitionPath))
            {
                failures.Add(new(id, null, [new("definitionPath", "required", "definitionPath must name the connector definition file.")]));
                continue;
            }

            var path = Path.GetFullPath(instance.DefinitionPath);
            if (!definitions.TryGetValue(path, out var source))
            {
                try
                {
                    source = (readDefinition(path), null);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
                {
                    source = (null, ex.Message);
                }

                definitions[path] = source;
            }

            if (source.Json is null)
            {
                failures.Add(new(id, instance.DefinitionPath, [new("definitionPath", "definition-unreadable", $"Cannot read '{instance.DefinitionPath}': {source.Error}")]));
                continue;
            }

            var options = new DeclarativeConnectorValidationOptions(instance.AllowPrivateNetwork);
            var parsed = DeclarativeConnectorDocument.Parse(source.Json, options);
            if (!parsed.IsValid)
            {
                failures.Add(new(id, instance.DefinitionPath, parsed.Diagnostics));
                continue;
            }

            var spec = parsed.Spec!;
            if (instance.BaseUrlOverride is not null)
            {
                var overridden = DeclarativeConnectorDocument.ValidateBaseUrl(instance.BaseUrlOverride, "baseUrlOverride", options, diagnostics);
                if (overridden is null)
                {
                    failures.Add(new(id, instance.DefinitionPath, diagnostics));
                    continue;
                }

                spec = spec with { BaseUri = overridden };
            }

            var secretReference = instance.SecretReference ?? spec.SecretReference;
            if (spec.AuthenticationType != DeclarativeAuthenticationType.None &&
                (secretReference is null || !System.Text.RegularExpressions.Regex.IsMatch(secretReference, "^[a-z0-9][a-z0-9._-]{0,63}$")))
            {
                failures.Add(new(id, instance.DefinitionPath, [new("secretReference", "invalid-secret-reference", "The instance's secretReference is not a valid secret name.")]));
                continue;
            }

            var instrumentMap = BuildInstrumentMap(instance, diagnostics);
            var permittedUses = ParsePermittedUses(instance.PermittedUses, diagnostics);
            if (diagnostics.Count > 0)
            {
                failures.Add(new(id, instance.DefinitionPath, diagnostics));
                continue;
            }

            var environment = string.IsNullOrWhiteSpace(instance.Environment) ? "production" : instance.Environment.Trim().ToLowerInvariant();
            var instanceSettings = DeclarativeConnectorEvidence.ComputeInstanceSettings(instrumentMap, permittedUses?.Select(static u => u.ToString()));
            var instanceRevision = DeclarativeConnectorEvidence.ComputeInstanceRevision(
                spec.Revision, id, spec.BaseUri.AbsoluteUri, environment, secretReference, instance.Priority, instance.AllowPrivateNetwork,
                instanceSettings);
            found.Add(new(instance with { InstanceId = id }, spec,
                new DeclarativeConnectorProvenance(id, spec.ConnectorId, spec.ConnectorVersion, spec.Revision, instanceRevision,
                    environment, spec.BaseUri.Host, spec.PriceBasis, spec.Currency),
                secretReference,
                DeclarativeConnectorDocument.Export(parsed.Definition!),
                instrumentMap,
                permittedUses));
        }

        return new(found, failures, disabled);
    }

    /// <summary>
    /// Activates one discovered instance. Returns null with a diagnostic when its secret is missing
    /// or its shared request budget conflicts with another instance's.
    /// </summary>
    public DeclarativeHistoricalDataProvider? Activate(
        DeclarativeConnectorInstanceDescriptor descriptor,
        out DeclarativeConnectorInstanceFailure? failure,
        ILogger? log = null)
    {
        ArgumentNullException.ThrowIfNull(descriptor);
        ObjectDisposedException.ThrowIf(_disposed, this);
        failure = null;
        var spec = descriptor.Spec;
        var id = descriptor.Provenance.InstanceId;

        string? secret = null;
        if (spec.AuthenticationType != DeclarativeAuthenticationType.None)
        {
            secret = _secrets.Resolve(descriptor.SecretReference!);
            if (secret is null)
            {
                failure = new(id, descriptor.Config.DefinitionPath, [new("secretReference", "missing-secret",
                    $"Secret '{descriptor.SecretReference}' is not configured. Supply it through {_secrets.Describe(descriptor.SecretReference!)}.")]);
                return null;
            }
        }

        RateLimiter? shared;
        try
        {
            var budget = new RequestBudgetConfiguration(spec.RateLimitRequests, spec.RateLimitWindow, TimeSpan.Zero);
            var quotaName = $"declarative:{spec.ConnectorId}@{spec.BaseUri.Host}";
            shared = spec.RateLimitScope switch
            {
                // One adapter per instance normally owns this budget. Bars, exchange-rate fixings and
                // interest-rate fixings are activated separately, so an instance that declares more
                // than one of them must share it explicitly.
                DeclarativeRateLimitScope.Instance => (spec.HistoricalBars is null ? 0 : 1) + (spec.FxFixings is null ? 0 : 1) + (spec.RateFixings is null ? 0 : 1) < 2
                    ? null
                    : _quotas.GetOrCreate(quotaName, $"instance:{id}", "historical-bars", budget),
                DeclarativeRateLimitScope.Connector => _quotas.GetOrCreate(quotaName, "connector-wide", "historical-bars", budget),
                _ => _quotas.GetOrCreate(quotaName, secret ?? "anonymous", "historical-bars", budget)
            };
        }
        catch (InvalidOperationException)
        {
            failure = new(id, descriptor.Config.DefinitionPath, [new("rateLimit", "conflicting-shared-budget",
                "Another instance shares this provider's request budget with different limits. Instances that share a budget must declare the same rateLimit.")]);
            return null;
        }

        var instruments = descriptor.InstrumentMap ?? DeclarativeInstrumentMap.PassThrough;
        if (instruments.WindowSource is not null && _instrumentWindows is null)
        {
            failure = new(id, descriptor.Config.DefinitionPath, [new("instrumentSource", "instrument-source-unavailable",
                $"The instance loads instrument windows from {instruments.WindowSource}, which this host does not provide. Configure windows in instrumentMap or register the source.")]);
            return null;
        }

        var allowPrivate = descriptor.Config.AllowPrivateNetwork;
        var handler = _handlers.GetOrAdd($"{spec.ConnectorId}|{(allowPrivate ? "private" : "public")}", _ => _handlerFactory(allowPrivate));
        var gate = _gates.GetOrAdd($"{spec.ConnectorId}|{spec.BaseUri.Host}", _ => new SemaphoreSlim(spec.MaxConcurrentRequests, spec.MaxConcurrentRequests));
        return new DeclarativeHistoricalDataProvider(spec, descriptor.Provenance, descriptor.Config.Priority,
            new HttpClient(handler, disposeHandler: false), gate, shared, descriptor.SecretReference, secret, log, _time, _enableResilience,
            _evidence is null ? null : new DeclarativeEvidenceRecorder(_evidence, descriptor, _time),
            instruments, instruments.WindowSource is null ? null : _instrumentWindows, descriptor.PermittedUses);
    }

    /// <summary>
    /// Discovers every enabled instance and activates those that serve historical bars, isolating
    /// each instance's failure. Instances that declare only other capabilities stay in the report
    /// but never become a price source.
    /// </summary>
    public (IReadOnlyList<DeclarativeHistoricalDataProvider> Providers, DeclarativeConnectorDiscoveryReport Report) CreateProviders(
        IEnumerable<DeclarativeConnectorInstanceConfig>? instances,
        ILogger? log = null,
        Func<string, string>? readDefinition = null)
    {
        var report = Discover(instances, readDefinition);
        var providers = new List<DeclarativeHistoricalDataProvider>();
        var failures = report.Failures.ToList();
        foreach (var descriptor in report.Instances.Where(static d => d.Spec.HistoricalBars is not null))
        {
            var provider = Activate(descriptor, out var failure, log);
            if (provider is not null)
                providers.Add(provider);
            else if (failure is not null)
                failures.Add(failure);
        }

        return (providers, report with { Failures = failures });
    }

    /// <summary>
    /// Every configured instance as a source-resolution candidate: activated instances as
    /// <c>active</c>, registered-but-unactivated ones as <c>inactive</c>, disabled ones as
    /// <c>disabled</c> and invalid ones as <c>rejected</c>, each with the reason. Only checks
    /// whether a secret is present (never returns or logs it) and contacts nothing.
    /// </summary>
    public IReadOnlyList<HistoricalSourceCandidate> DescribeCandidates(
        DeclarativeConnectorDiscoveryReport report,
        IEnumerable<string>? activatedInstanceIds = null)
    {
        ArgumentNullException.ThrowIfNull(report);
        var activated = activatedInstanceIds?.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var candidates = new List<HistoricalSourceCandidate>();
        var registered = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var descriptor in report.Instances)
        {
            registered.Add(descriptor.Provenance.InstanceId);
            var failure = report.Failures.FirstOrDefault(f => string.Equals(f.InstanceId, descriptor.Provenance.InstanceId, StringComparison.OrdinalIgnoreCase));
            if (descriptor.Spec.HistoricalBars is null)
            {
                candidates.Add(descriptor.ToSourceCandidate(false, "The instance declares no historical-bar capability."));
                continue;
            }

            var isActive = activated?.Contains(descriptor.Provenance.InstanceId) ?? failure is null && IsActivatable(descriptor);
            candidates.Add(descriptor.ToSourceCandidate(isActive, failure?.Diagnostics.FirstOrDefault()?.Message
                ?? (descriptor.SecretReference is null ? "The instance is not activated." : $"Secret '{descriptor.SecretReference}' is not configured. Supply it through {_secrets.Describe(descriptor.SecretReference)}.")));
        }

        foreach (var id in report.DisabledInstanceIds)
            candidates.Add(new(id, "declarative", "disabled", int.MaxValue, null, null, [], null, null, "The instance is disabled; evidence it produced is retained."));
        foreach (var failure in report.Failures.Where(f => !registered.Contains(f.InstanceId)))
            candidates.Add(new(failure.InstanceId, "declarative", "rejected", int.MaxValue, null, null, [], null, null,
                failure.Diagnostics.FirstOrDefault()?.Message ?? "The instance configuration is invalid."));
        return candidates;
    }

    private bool IsActivatable(DeclarativeConnectorInstanceDescriptor descriptor)
        => (descriptor.InstrumentMap?.WindowSource is null || _instrumentWindows is not null) &&
           (descriptor.Spec.AuthenticationType == DeclarativeAuthenticationType.None ||
            descriptor.SecretReference is not null && _secrets.Resolve(descriptor.SecretReference) is not null);

    private static DeclarativeInstrumentMap? BuildInstrumentMap(
        DeclarativeConnectorInstanceConfig instance, List<DeclarativeConnectorDiagnostic> diagnostics)
    {
        var policy = DeclarativeInstrumentMap.ParsePolicy(instance.UnmappedInstruments);
        if (policy is null)
        {
            diagnostics.Add(new("unmappedInstruments", "invalid-policy", "unmappedInstruments must be 'passThrough' or 'refuse'."));
            return null;
        }

        var windows = new List<DeclarativeInstrumentWindow>();
        var entries = instance.InstrumentMap ?? [];
        for (var i = 0; i < entries.Length; i++)
        {
            var entry = entries[i];
            if (entry is null)
            {
                diagnostics.Add(new($"instrumentMap[{i}]", "required", "An instrument window cannot be empty."));
                continue;
            }

            var from = ParseDate(entry.EffectiveFrom, $"instrumentMap[{i}].effectiveFrom", diagnostics);
            var to = ParseDate(entry.EffectiveTo, $"instrumentMap[{i}].effectiveTo", diagnostics);
            windows.Add(new(entry.CanonicalSymbol ?? string.Empty, entry.ProviderSymbol ?? string.Empty, from, to));
        }

        string? windowSource = null;
        if (!string.IsNullOrWhiteSpace(instance.InstrumentSource) &&
            !string.Equals(instance.InstrumentSource.Trim(), "configuration", StringComparison.OrdinalIgnoreCase))
        {
            if (string.Equals(instance.InstrumentSource.Trim(), "securityMaster", StringComparison.OrdinalIgnoreCase))
                windowSource = DeclarativeInstrumentMap.SecurityMasterOrigin;
            else
                diagnostics.Add(new("instrumentSource", "invalid-instrument-source", "instrumentSource must be 'configuration' or 'securityMaster'."));
        }

        return diagnostics.Count > 0 ? null : DeclarativeInstrumentMap.Create(windows, policy.Value, diagnostics)?.WithWindowSource(windowSource);

        static DateOnly? ParseDate(string? value, string path, List<DeclarativeConnectorDiagnostic> diagnostics)
        {
            if (string.IsNullOrWhiteSpace(value))
                return null;
            if (DateOnly.TryParseExact(value.Trim(), "yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture,
                    System.Globalization.DateTimeStyles.None, out var date))
                return date;
            diagnostics.Add(new(path, "invalid-date", $"'{value}' is not a yyyy-MM-dd session date."));
            return null;
        }
    }

    private static IReadOnlyList<HistoricalDataUse>? ParsePermittedUses(string[]? values, List<DeclarativeConnectorDiagnostic> diagnostics)
    {
        if (values is null)
            return null;
        var uses = new List<HistoricalDataUse>();
        for (var i = 0; i < values.Length; i++)
        {
            var value = values[i];
            if (string.IsNullOrWhiteSpace(value) || char.IsDigit(value.Trim()[0]) || HistoricalSourceResolver.ParseUse(value) is not { } use)
            {
                diagnostics.Add(new($"permittedUses[{i}]", "invalid-use",
                    $"'{value}' is not a use. Choose from research, backtest, display, redistribution, valuation."));
                continue;
            }

            if (!uses.Contains(use))
                uses.Add(use);
        }

        return uses.Order().ToArray();
    }

    /// <inheritdoc />
    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        foreach (var handler in _handlers.Values)
            handler.Dispose();
        foreach (var gate in _gates.Values)
            gate.Dispose();
        _quotas.Dispose();
    }

    /// <summary>
    /// Pooled handler that follows no redirects and, without private-network permission, refuses
    /// to connect to loopback, private or link-local addresses after DNS resolution.
    /// </summary>
    internal static HttpMessageHandler CreateGuardedHandler(bool allowPrivateNetwork)
    {
        var handler = new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            AutomaticDecompression = DecompressionMethods.All,
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            MaxConnectionsPerServer = 16,
            UseCookies = false
        };

        if (!allowPrivateNetwork)
        {
            handler.ConnectCallback = async (context, ct) =>
            {
                // Through an outbound proxy the socket goes to the proxy, so the target host is
                // checked by name here and the proxy connection itself is left to the host's policy.
                var target = context.InitialRequestMessage.RequestUri?.IdnHost ?? context.DnsEndPoint.Host;
                var viaProxy = !string.Equals(target, context.DnsEndPoint.Host, StringComparison.OrdinalIgnoreCase);
                var targetAddresses = await Dns.GetHostAddressesAsync(target, ct).ConfigureAwait(false);
                var permitted = targetAddresses.Where(static a => !DeclarativeNetworkPolicy.IsPrivateOrLocal(a)).ToArray();
                if (permitted.Length == 0)
                    throw new HttpRequestException($"Declarative connector host '{target}' resolves only to private or local addresses.");

                var endpoints = viaProxy
                    ? await Dns.GetHostAddressesAsync(context.DnsEndPoint.Host, ct).ConfigureAwait(false)
                    : permitted;
                var socket = new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
                try
                {
                    await socket.ConnectAsync(endpoints, context.DnsEndPoint.Port, ct).ConfigureAwait(false);
                    return new NetworkStream(socket, ownsSocket: true);
                }
                catch
                {
                    socket.Dispose();
                    throw;
                }
            };
        }

        return handler;
    }
}

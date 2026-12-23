using Meridian.Core.Config;
using Meridian.Contracts.Api;
using Meridian.Contracts.RuleEvaluation;

namespace Meridian.Application.ProviderRouting;

/// <summary>
/// Returns built-in and configured provider presets.
/// </summary>
public sealed class ProviderPresetService
{
    private readonly UI.ConfigStore _store;

    public ProviderPresetService(UI.ConfigStore store)
    {
        _store = store;
    }

    public Task<IReadOnlyList<ProviderPresetDto>> GetPresetsAsync(CancellationToken ct = default)
    {
        var cfg = _store.Load();
        var presets = ProviderRoutingConfigExtensions.GetEffectivePresets(cfg)
            .Select(ProviderRoutingMapper.ToDto)
            .ToArray();
        return Task.FromResult<IReadOnlyList<ProviderPresetDto>>(presets);
    }

    public async Task<ProviderPresetDto?> ApplyAsync(string presetId, CancellationToken ct = default)
    {
        return await _store.UpdateRequiredAsync<ProviderPresetDto?>(cfg =>
        {
            var section = ProviderRoutingConfigExtensions.GetSection(cfg);
            var presets = ProviderRoutingConfigExtensions.GetEffectivePresets(cfg).ToList();
            var target = presets.FirstOrDefault(p => string.Equals(p.PresetId, presetId, StringComparison.OrdinalIgnoreCase));
            if (target is null)
                return (cfg, null);

            presets = presets
                .Select(p => p with { IsEnabled = string.Equals(p.PresetId, presetId, StringComparison.OrdinalIgnoreCase) })
                .ToList();

            var persisted = presets.Where(p => !p.IsBuiltIn || p.IsEnabled).ToArray();
            return (cfg with
            {
                ProviderConnections = section with
                {
                    Presets = persisted
                }
            }, ProviderRoutingMapper.ToDto(presets.First(p => p.IsEnabled)));
        }, ct).ConfigureAwait(false);
    }
}

/// <summary>
/// Calculates trust scores for configured provider connections.
/// </summary>
public sealed class ProviderTrustScoringService
{
    internal const string DecisionSchemaVersion = "1.0.0";
    internal const string KernelVersion = "provider-trust-csharp-v1";

    private readonly UI.ConfigStore _store;
    private readonly ProviderSdk.IProviderConnectionHealthSource _healthSource;

    public ProviderTrustScoringService(UI.ConfigStore store, ProviderSdk.IProviderConnectionHealthSource healthSource)
    {
        _store = store;
        _healthSource = healthSource;
    }

    public Task<IReadOnlyList<ProviderTrustSnapshotDto>> GetTrustSnapshotsAsync(CancellationToken ct = default)
        => GetTrustSnapshotsCoreAsync(null, ct);

    /// <summary>Evaluates only connections belonging to the authorized tenant in the captured configuration.</summary>
    public Task<IReadOnlyList<ProviderTrustSnapshotDto>> GetTrustSnapshotsForTenantAsync(string tenantId, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tenantId);
        return GetTrustSnapshotsCoreAsync(tenantId.Trim(), ct);
    }

    private async Task<IReadOnlyList<ProviderTrustSnapshotDto>> GetTrustSnapshotsCoreAsync(string? tenantId, CancellationToken ct)
    {
        var cfg = _store.Load();
        var section = ProviderRoutingConfigExtensions.GetSection(cfg);
        // A connection with more than one certification row has no single certification to trust,
        // so it is scored as uncertified rather than failing every tenant's snapshot read.
        var certifications = (section.Certifications ?? Array.Empty<ProviderCertificationConfig>())
            .GroupBy(c => c.ConnectionId, StringComparer.OrdinalIgnoreCase)
            .Where(group => group.Count() == 1)
            .ToDictionary(group => group.Key, group => group.Single(), StringComparer.OrdinalIgnoreCase);

        var snapshots = new List<ProviderTrustSnapshotDto>();
        var visibleConnections = (section.Connections ?? []).GroupBy(connection => connection.ConnectionId, StringComparer.OrdinalIgnoreCase)
            .Where(group => group.Count() == 1).Select(group => group.Single());
        foreach (var connection in visibleConnections)
        {
            if (tenantId is not null && connection.TenantId != tenantId)
                continue;
            // Tenant trust never scores by another owner's family-wide health telemetry.
            var health = tenantId is null
                ? await _healthSource.GetHealthAsync(connection.ConnectionId, connection.ProviderFamilyId, ct).ConfigureAwait(false)
                : await _healthSource.GetConnectionHealthAsync(connection.ConnectionId, connection.ProviderFamilyId, ct).ConfigureAwait(false);
            certifications.TryGetValue(connection.ConnectionId, out var certification);
            var reasons = new List<DecisionReason>();
            var score = 100.0;

            if (!connection.Enabled)
            {
                score -= 60;
                reasons.Add(new DecisionReason(
                    RuleId: "provider-trust.connection-enabled",
                    Weight: -60,
                    ReasonCode: "CONNECTION_DISABLED",
                    HumanExplanation: "Connection is disabled.",
                    Severity: DecisionSeverity.Critical,
                    EvidenceRefs: [$"connection:{connection.ConnectionId}"]));
            }

            if (!health.IsKnown)
            {
                score -= 10;
                reasons.Add(new DecisionReason(
                    RuleId: "provider-trust.health-unknown",
                    Weight: -10,
                    ReasonCode: "HEALTH_UNKNOWN",
                    HumanExplanation: "Health is unknown: no telemetry measures this connection.",
                    Severity: DecisionSeverity.Warning,
                    EvidenceRefs: [$"health-status:{health.Status}"]));
            }

            if (!health.IsHealthy)
            {
                score -= 35;
                reasons.Add(new DecisionReason(
                    RuleId: "provider-trust.health-status",
                    Weight: -35,
                    ReasonCode: "HEALTH_NOT_HEALTHY",
                    HumanExplanation: $"Health check status is {health.Status}.",
                    Severity: DecisionSeverity.Error,
                    EvidenceRefs: [$"health-status:{health.Status}"]));
            }

            if (!connection.ProductionReady)
            {
                score -= 10;
                reasons.Add(new DecisionReason(
                    RuleId: "provider-trust.production-ready",
                    Weight: -10,
                    ReasonCode: "PRODUCTION_READY_FALSE",
                    HumanExplanation: "Connection has not been marked production ready.",
                    Severity: DecisionSeverity.Warning,
                    EvidenceRefs: [$"connection:{connection.ConnectionId}"]));
            }

            var isCertificationFresh = certification is not null &&
                                       (certification.ExpiresAt is null || certification.ExpiresAt >= DateTimeOffset.UtcNow);
            if (certification is null)
            {
                score -= 15;
                reasons.Add(new DecisionReason(
                    RuleId: "provider-trust.certification-presence",
                    Weight: -15,
                    ReasonCode: "CERTIFICATION_MISSING",
                    HumanExplanation: "No certification run has been recorded.",
                    Severity: DecisionSeverity.Warning,
                    EvidenceRefs: [$"connection:{connection.ConnectionId}"]));
            }
            else if (string.Equals(certification.Status, nameof(ProviderSdk.ProviderVerificationOutcome.Unverified), StringComparison.OrdinalIgnoreCase))
            {
                score -= 15;
                reasons.Add(new DecisionReason(
                    RuleId: "provider-trust.verification",
                    Weight: -15,
                    ReasonCode: "CERTIFICATION_UNVERIFIED",
                    HumanExplanation: "Unverified: certification made no vendor contact with this connection's credentials.",
                    Severity: DecisionSeverity.Warning,
                    EvidenceRefs: [$"certification-status:{certification.Status}"]));
            }

            if (certification is not null && !isCertificationFresh)
            {
                score -= 20;
                reasons.Add(new DecisionReason(
                    RuleId: "provider-trust.certification-freshness",
                    Weight: -20,
                    ReasonCode: "CERTIFICATION_EXPIRED",
                    HumanExplanation: "Certification has expired.",
                    Severity: DecisionSeverity.Error,
                    EvidenceRefs: [$"certification-expiry:{certification.ExpiresAt:O}"]));
            }

            var clampedScore = Math.Clamp(score, 0, 100);
            var decision = new DecisionResult<double>(
                Score: clampedScore,
                Reasons: reasons,
                Trace: new DecisionTrace(
                    SchemaVersion: DecisionSchemaVersion,
                    KernelVersion: KernelVersion,
                    EvaluatedAt: DateTimeOffset.UtcNow,
                    CorrelationId: null,
                    Metadata: new Dictionary<string, string?>
                    {
                        ["kernel"] = "provider-trust",
                        ["connectionId"] = connection.ConnectionId,
                        ["providerFamilyId"] = connection.ProviderFamilyId
                    }));

            snapshots.Add(new ProviderTrustSnapshotDto(
                ConnectionId: connection.ConnectionId,
                ProviderFamilyId: connection.ProviderFamilyId,
                Score: decision.Score,
                IsHealthy: health.IsHealthy,
                HealthStatus: health.Status,
                IsProductionReady: connection.ProductionReady,
                IsCertificationFresh: isCertificationFresh,
                Signals: decision.Reasons.Select(r => r.HumanExplanation).ToArray(),
                Decision: decision)
            { HealthCheckedAt = health.IsKnown ? health.CheckedAt : null });
        }

        return snapshots;
    }
}

/// <summary>
/// Runs and persists provider certifications.
/// </summary>
public sealed class ProviderCertificationService
{
    private readonly UI.ConfigStore _store;
    private readonly IProviderFamilyCatalogService _catalog;
    private readonly ProviderSdk.IProviderCertificationRunner _runner;
    private readonly IReadOnlyList<IProviderConnectionVerifier> _verifiers;

    public ProviderCertificationService(
        UI.ConfigStore store,
        IProviderFamilyCatalogService catalog,
        ProviderSdk.IProviderCertificationRunner runner,
        IEnumerable<IProviderConnectionVerifier>? verifiers = null)
    {
        _store = store;
        _catalog = catalog;
        _runner = runner;
        _verifiers = verifiers?.ToArray() ?? [];
    }

    public Task<IReadOnlyList<ProviderCertificationDto>> GetCertificationsAsync(CancellationToken ct = default)
    {
        var cfg = _store.Load();
        var certifications = (ProviderRoutingConfigExtensions.GetSection(cfg).Certifications ?? Array.Empty<ProviderCertificationConfig>())
            .Select(ProviderRoutingMapper.ToDto)
            .ToArray();
        return Task.FromResult<IReadOnlyList<ProviderCertificationDto>>(certifications);
    }

    public async Task<ProviderCertificationDto?> RunAsync(string connectionId, CancellationToken ct = default)
    {
        var cfg = _store.LoadRequired();
        var section = ProviderRoutingConfigExtensions.GetSection(cfg);
        var matches = (section.Connections ?? Array.Empty<ProviderConnectionConfig>())
            .Where(c => string.Equals(c.ConnectionId, connectionId, StringComparison.OrdinalIgnoreCase)).ToArray();
        if (matches.Length == 0)
            return null;
        if (matches.Length != 1)
            throw new InvalidOperationException("Certification connection is ambiguous.");
        var connection = matches[0];
        var expectedConnection = System.Text.Json.JsonSerializer.Serialize(connection);

        // Prefer a verifier that contacts the vendor with this connection's own credentials. The family
        // runner cannot prove a connection, so its best possible outcome is Unverified.
        ProviderSdk.ProviderCertificationRunResult result;
        var verifier = _verifiers.FirstOrDefault(candidate => candidate.CanVerify(connection));
        if (verifier is not null)
        {
            var test = await verifier.VerifyAsync(connection, ct).ConfigureAwait(false);
            result = ProviderCertificationOutcomes.ToRunResult(connection.ConnectionId, test);
        }
        else
        {
            var adapter = _catalog.GetFamily(connection.ProviderFamilyId);
            if (adapter is null)
                return null;

            result = await _runner.RunAsync(connection.ConnectionId, adapter, ct).ConfigureAwait(false);
        }

        var outcome = result.VerificationOutcome;
        var productionReady = outcome == ProviderSdk.ProviderVerificationOutcome.Verified;

        if (!string.Equals(result.ConnectionId, connection.ConnectionId, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Certification result does not match the requested connection.");
        return await _store.UpdateRequiredAsync<ProviderCertificationDto?>(current =>
        {
            var currentSection = ProviderRoutingConfigExtensions.GetSection(current);
            var retained = (currentSection.Connections ?? [])
                .Where(c => string.Equals(c.ConnectionId, connectionId, StringComparison.OrdinalIgnoreCase)).ToArray();
            if (retained.Length != 1 || System.Text.Json.JsonSerializer.Serialize(retained[0]) != expectedConnection)
                throw new InvalidOperationException("Connection changed while certification was running; retry against current configuration.");
            var certifications = (currentSection.Certifications ?? Array.Empty<ProviderCertificationConfig>()).ToList();
            var nextCertification = new ProviderCertificationConfig(
                ConnectionId: connection.ConnectionId,
                Status: outcome.ToString(),
                LastRunAt: result.RanAt,
                ExpiresAt: productionReady ? result.RanAt.AddDays(30) : result.RanAt.AddDays(7),
                ProductionReady: productionReady,
                Checks: result.Checks.ToArray(),
                Notes: outcome switch
                {
                    ProviderSdk.ProviderVerificationOutcome.Verified => ["Certification passed: the vendor confirmed this connection's credentials."],
                    ProviderSdk.ProviderVerificationOutcome.Unverified => ["Certification unverified: no vendor contact proved this connection, so it is not production ready."],
                    _ => ["Certification failed."]
                });

            var existingIndex = certifications.FindIndex(c => string.Equals(c.ConnectionId, connection.ConnectionId, StringComparison.OrdinalIgnoreCase));
            if (existingIndex >= 0)
                certifications[existingIndex] = nextCertification;
            else
                certifications.Add(nextCertification);

            var connections = (currentSection.Connections ?? Array.Empty<ProviderConnectionConfig>())
                .Select(c => string.Equals(c.ConnectionId, connection.ConnectionId, StringComparison.OrdinalIgnoreCase)
                    ? c with { ProductionReady = productionReady }
                    : c)
                .ToArray();

            return (current with
            {
                ProviderConnections = currentSection with
                {
                    Connections = connections,
                    Certifications = certifications.ToArray()
                }
            }, ProviderRoutingMapper.ToDto(nextCertification));
        }, ct).ConfigureAwait(false);
    }
}

/// <summary>
/// Converts route decisions into API-facing explainability models.
/// </summary>
public sealed class ProviderRouteExplainabilityService
{
    private readonly IBestOfBreedProviderSelector _selector;
    private readonly ProviderRoutingService _routingService;

    public ProviderRouteExplainabilityService(
        IBestOfBreedProviderSelector selector,
        ProviderRoutingService routingService)
    {
        _selector = selector;
        _routingService = routingService;
    }

    public async Task<RoutePreviewResponse> PreviewAsync(RoutePreviewRequest request, CancellationToken ct = default)
    {
        var result = await _selector.SelectAsync(ProviderRoutingMapper.ToRouteContext(request), ct).ConfigureAwait(false);
        return ProviderRoutingMapper.ToDto(result);
    }

    public async Task<RoutePreviewResponse> PreviewForTenantAsync(RoutePreviewRequest request, string tenantId, CancellationToken ct = default)
    {
        var routeContext = ProviderRoutingMapper.ToRouteContext(request);
        var result = request.ProposedConfig is null
            ? await _selector.SelectForTenantAsync(routeContext, tenantId, ct).ConfigureAwait(false)
            : await _selector.PreviewForTenantAsync(routeContext, tenantId, request.ProposedConfig, ct).ConfigureAwait(false);
        var dto = ProviderRoutingMapper.ToDto(result);
        return dto with
        {
            IsProposed = request.ProposedConfig is not null,
            Warnings = string.Equals(dto.SelectedProviderFamilyId, "synthetic", StringComparison.OrdinalIgnoreCase)
                ? ["FABRICATED DATA: the selected route serves Synthetic data. It is unsuitable as observed market evidence."]
                : []
        };
    }

    public Task<IReadOnlyList<RoutePreviewResponse>> GetHistoryAsync(CancellationToken ct = default)
        => Task.FromResult<IReadOnlyList<RoutePreviewResponse>>(_routingService.GetRouteHistory()
            .Select(ProviderRoutingMapper.ToDto)
            .ToArray());
}

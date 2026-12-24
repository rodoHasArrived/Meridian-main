using Meridian.Core.Config;
using Meridian.Contracts.Domain.Models;
using Meridian.Contracts.SecurityMaster;
using Meridian.Infrastructure.Adapters.Declarative;
using Meridian.ProviderSdk;
using Meridian.ProviderSdk.Declarative;

namespace Meridian.Application.Backfill;

/// <summary>One registered declarative provider instance as an operator sees it. Never carries a secret value.</summary>
/// <param name="InstanceId">Provider-instance identity (the <c>Source</c> of its bars).</param>
/// <param name="ConnectorId">Provider type.</param>
/// <param name="DisplayName">Definition display name.</param>
/// <param name="ConnectorVersion">Definition author version.</param>
/// <param name="DefinitionRevision">Definition content revision.</param>
/// <param name="InstanceRevision">Definition plus instance settings revision.</param>
/// <param name="Environment">Environment label.</param>
/// <param name="BaseHost">Host every request is confined to.</param>
/// <param name="PriceBasis">Declared price basis; <c>notApplicable</c> when the instance serves no historical bars.</param>
/// <param name="Currency">Declared currency of bars, or the base currency of an instance that only publishes fixings.</param>
/// <param name="Markets">Declared markets.</param>
/// <param name="Priority">Fallback priority.</param>
/// <param name="AuthenticationType">none, bearer, header or query.</param>
/// <param name="SecretReference">Secret name, when the instance authenticates.</param>
/// <param name="SecretSource">Where an operator supplies the secret.</param>
/// <param name="RevisionRetained">Whether this exact instance revision is already retained as evidence.</param>
/// <param name="Capabilities">Read capabilities the definition declares (<c>historicalBars</c>, <c>corporateActions</c>, <c>fxFixings</c>).</param>
/// <param name="UpstreamLineage">Upstream source the instance redistributes, used when independent confirmations are counted.</param>
public sealed record DeclarativeConnectorInstanceView(
    string InstanceId,
    string ConnectorId,
    string DisplayName,
    string ConnectorVersion,
    string DefinitionRevision,
    string InstanceRevision,
    string Environment,
    string BaseHost,
    string PriceBasis,
    string Currency,
    IReadOnlyList<string> Markets,
    int Priority,
    string AuthenticationType,
    string? SecretReference,
    string? SecretSource,
    bool RevisionRetained,
    IReadOnlyList<string>? Capabilities = null,
    string? UpstreamLineage = null);

/// <summary>
/// Explainable source resolution for a historical-bar requirement, computed without contacting
/// any provider. Secret presence is checked; secret values are never returned.
/// </summary>
/// <param name="Decision">Eligible sources in order and why every other source was excluded.</param>
/// <param name="Scope">Which sources were considered.</param>
public sealed record DeclarativeSourceResolutionResponse(HistoricalSourceDecision Decision, string Scope);

/// <summary>An instance that was not registered, with its diagnostics.</summary>
public sealed record DeclarativeConnectorFailureView(
    string InstanceId,
    string? DefinitionPath,
    IReadOnlyList<DeclarativeConnectorDiagnostic> Diagnostics);

/// <summary>Registered, disabled, rejected and removed-but-retained declarative instances.</summary>
/// <param name="Instances">Registered (enabled, valid) instances.</param>
/// <param name="DisabledInstanceIds">Configured but disabled; excluded from new requests.</param>
/// <param name="Failures">Configured but rejected, with actionable diagnostics.</param>
/// <param name="RetainedOnlyInstanceIds">No longer configured, but evidence is still retained and readable.</param>
/// <param name="EvidenceRetained">Whether the host retains revisions and receipts durably.</param>
public sealed record DeclarativeConnectorCatalogResponse(
    IReadOnlyList<DeclarativeConnectorInstanceView> Instances,
    IReadOnlyList<string> DisabledInstanceIds,
    IReadOnlyList<DeclarativeConnectorFailureView> Failures,
    IReadOnlyList<string> RetainedOnlyInstanceIds,
    bool EvidenceRetained);

/// <summary>Outcome of validating a definition document without registering or contacting anything.</summary>
/// <param name="Valid">Whether the definition can be registered.</param>
/// <param name="ConnectorId">Provider type, when readable.</param>
/// <param name="ConnectorVersion">Author version, when readable.</param>
/// <param name="Revision">Content revision, when valid.</param>
/// <param name="PriceBasis">Declared basis, when valid.</param>
/// <param name="Currency">Declared currency, when valid.</param>
/// <param name="Diagnostics">Every problem found.</param>
/// <param name="CanonicalDefinition">The credential-free export that the revision is computed over, when valid.</param>
public sealed record DeclarativeConnectorValidationResponse(
    bool Valid,
    string? ConnectorId,
    string? ConnectorVersion,
    string? Revision,
    string? PriceBasis,
    string? Currency,
    IReadOnlyList<DeclarativeConnectorDiagnostic> Diagnostics,
    string? CanonicalDefinition);

/// <summary>Retained configuration revisions of one instance.</summary>
public sealed record DeclarativeConnectorRevisionsResponse(
    string InstanceId,
    bool Configured,
    bool EvidenceRetained,
    IReadOnlyList<DeclarativeConnectorRevisionRecord> Revisions);

/// <summary>Retained acquisition receipts of one instance and the observation revisions they show.</summary>
public sealed record DeclarativeConnectorReceiptsResponse(
    string InstanceId,
    bool EvidenceRetained,
    IReadOnlyList<DeclarativeAcquisitionReceipt> Receipts,
    int UnverifiableEntries,
    IReadOnlyList<DeclarativeObservationRevision> ObservationRevisions);

/// <summary>Receipt-derived health of declarative instances, configured or retained-only.</summary>
/// <param name="EvidenceRetained">Whether the host retains receipts; without them every instance is <c>no-evidence</c>.</param>
/// <param name="Instances">One assessment per instance, failing first.</param>
public sealed record DeclarativeConnectorHealthResponse(
    bool EvidenceRetained,
    IReadOnlyList<DeclarativeInstanceHealthAssessment> Instances);

/// <summary>
/// Read-only operator view over declarative connectors: what is registered, what was rejected and
/// why, which configuration revisions produced past acquisitions, and what each acquisition
/// admitted or refused. Nothing here activates an instance, reads a secret value or contacts a
/// provider.
/// </summary>
public sealed class DeclarativeConnectorCatalogService
{
    /// <summary>Largest definition document accepted for validation.</summary>
    public const int MaxDefinitionBytes = 256 * 1024;

    private readonly DeclarativeConnectorRuntime _runtime;
    private readonly IDeclarativeConnectorEvidenceStore? _evidence;
    private readonly Func<string, string>? _readDefinition;

    /// <param name="runtime">Runtime used for discovery (validation only).</param>
    /// <param name="evidence">Durable evidence store, when the host retains evidence.</param>
    /// <param name="readDefinition">Definition reader; defaults to the file system.</param>
    public DeclarativeConnectorCatalogService(
        DeclarativeConnectorRuntime? runtime = null,
        IDeclarativeConnectorEvidenceStore? evidence = null,
        Func<string, string>? readDefinition = null)
    {
        _runtime = runtime ?? DeclarativeConnectorRuntime.Shared;
        _evidence = evidence;
        _readDefinition = readDefinition;
    }

    /// <summary>Describes configured instances and instances that only have retained evidence.</summary>
    public async Task<DeclarativeConnectorCatalogResponse> GetCatalogAsync(
        IReadOnlyList<DeclarativeConnectorInstanceConfig>? configured, CancellationToken ct = default)
    {
        var report = _runtime.Discover(configured, _readDefinition);
        var retainedRevisions = _evidence is null
            ? new HashSet<string>(StringComparer.Ordinal)
            : (await _evidence.GetRevisionsAsync(ct: ct).ConfigureAwait(false)).Select(static r => r.InstanceRevision).ToHashSet(StringComparer.Ordinal);
        var instances = report.Instances
            .OrderBy(static d => d.Config.Priority)
            .ThenBy(static d => d.Provenance.InstanceId, StringComparer.Ordinal)
            .Select(d => new DeclarativeConnectorInstanceView(
                d.Provenance.InstanceId, d.Spec.ConnectorId, d.Spec.DisplayName, d.Spec.ConnectorVersion,
                d.Provenance.DefinitionRevision, d.Provenance.InstanceRevision, d.Provenance.Environment, d.Provenance.BaseHost,
                DescribeBasis(d.Spec), d.Provenance.Currency, d.Spec.Markets, d.Config.Priority,
                d.Spec.AuthenticationType.ToString().ToLowerInvariant(), d.SecretReference,
                d.SecretReference is null ? null : _runtime.DescribeSecret(d.SecretReference),
                retainedRevisions.Contains(d.Provenance.InstanceRevision),
                d.Spec.Capabilities,
                d.Spec.UpstreamLineage))
            .ToArray();

        var configuredIds = (configured ?? [])
            .Select(static c => (c.InstanceId ?? string.Empty).Trim())
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var retainedOnly = _evidence is null
            ? []
            : (await _evidence.GetInstanceIdsAsync(ct).ConfigureAwait(false)).Where(id => !configuredIds.Contains(id)).ToArray();

        return new(instances, report.DisabledInstanceIds,
            report.Failures.Select(static f => new DeclarativeConnectorFailureView(f.InstanceId, f.DefinitionPath, f.Diagnostics)).ToArray(),
            retainedOnly, _evidence is not null);
    }

    /// <summary>
    /// Validates a definition document. Private-network targets are always refused here: only an
    /// instance's operator configuration can permit them, never a shared definition.
    /// </summary>
    public static DeclarativeConnectorValidationResponse Validate(string? definitionJson)
    {
        if (string.IsNullOrWhiteSpace(definitionJson))
            return Invalid(new("$", "required", "Supply the connector definition JSON."));
        if (System.Text.Encoding.UTF8.GetByteCount(definitionJson) > MaxDefinitionBytes)
            return TooLarge();

        var parsed = DeclarativeConnectorDocument.Parse(definitionJson);
        if (!parsed.IsValid)
            return new(false, parsed.Definition?.ConnectorId, parsed.Definition?.ConnectorVersion, null, null, null, parsed.Diagnostics, null);

        var spec = parsed.Spec!;
        return new(true, spec.ConnectorId, spec.ConnectorVersion, spec.Revision, DescribeBasis(spec), spec.Currency,
            [], DeclarativeConnectorDocument.Export(parsed.Definition!));

        static DeclarativeConnectorValidationResponse Invalid(DeclarativeConnectorDiagnostic diagnostic)
            => new(false, null, null, null, null, null, [diagnostic], null);
    }

    /// <summary>The declared basis, or <c>notApplicable</c> for a definition that serves no price bars.</summary>
    private static string DescribeBasis(DeclarativeConnectorSpec spec)
        => spec.HistoricalBars is null ? "notApplicable" : spec.PriceBasis.ToString();

    /// <summary>The response for a definition larger than <see cref="MaxDefinitionBytes"/>.</summary>
    public static DeclarativeConnectorValidationResponse TooLarge()
        => new(false, null, null, null, null, null,
            [new("$", "too-large", $"Definitions are limited to {MaxDefinitionBytes / 1024} KiB.")], null);

    /// <summary>
    /// Resolves a historical-bar requirement against every configured declarative instance:
    /// mandatory constraints (state, entitlement for the use, price basis, currency, market,
    /// instrument identity, pinning) first, then priority. Contacts nothing.
    /// </summary>
    public DeclarativeSourceResolutionResponse Resolve(
        HistoricalSourceRequirement requirement, IReadOnlyList<DeclarativeConnectorInstanceConfig>? configured)
    {
        ArgumentNullException.ThrowIfNull(requirement);
        var report = _runtime.Discover(configured, _readDefinition);
        var decision = HistoricalSourceResolver.Resolve(requirement, _runtime.DescribeCandidates(report));
        return new(decision, "declarative-instances");
    }

    /// <summary>
    /// Resolves like <see cref="Resolve"/>, with each instance's health read from its retained
    /// receipts so eligible instances are ordered healthy, degraded, failing. Health never changes
    /// eligibility. Contacts nothing.
    /// </summary>
    public async Task<DeclarativeSourceResolutionResponse> ResolveAsync(
        HistoricalSourceRequirement requirement,
        IReadOnlyList<DeclarativeConnectorInstanceConfig>? configured,
        DateTimeOffset now,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(requirement);
        var report = _runtime.Discover(configured, _readDefinition);
        var candidates = _runtime.DescribeCandidates(report).ToList();
        if (_evidence is not null)
        {
            for (var i = 0; i < candidates.Count; i++)
            {
                if (!IsValidInstanceId(candidates[i].SourceId))
                    continue;
                var assessment = await AssessAsync(candidates[i].SourceId, now, DeclarativeInstanceHealthOptions.Default, ct).ConfigureAwait(false);
                candidates[i] = candidates[i].WithHealth(assessment);
            }
        }

        return new(HistoricalSourceResolver.Resolve(requirement, candidates), _evidence is null ? "declarative-instances" : "declarative-instances+health");
    }

    /// <summary>
    /// Builds a requirement from query values, or returns the problem when a value is invalid.
    /// </summary>
    public static (HistoricalSourceRequirement? Requirement, string? Error) ParseRequirement(
        string? symbol, string? from, string? to, string? priceBasis, string? currency, string? use, string? market, string? pin, string? completeness = null)
    {
        if (string.IsNullOrWhiteSpace(symbol) || symbol.Trim().Length > 64)
            return (null, "symbol is required (at most 64 characters).");
        if (!TryDate(from, out var start) || !TryDate(to, out var end))
            return (null, "from and to must be yyyy-MM-dd session dates.");
        if (start is { } s && end is { } e && s > e)
            return (null, "from must not be after to.");

        HistoricalPriceBasis? basis = null;
        if (!string.IsNullOrWhiteSpace(priceBasis))
        {
            if (DeclarativeConnectorDocument.ParsePriceBasis(priceBasis) is not { } parsed)
                return (null, "priceBasis must be raw, splitAdjusted, dividendAdjusted or fullyAdjusted.");
            basis = parsed;
        }

        if (!string.IsNullOrWhiteSpace(currency) && !System.Text.RegularExpressions.Regex.IsMatch(currency.Trim(), "^[A-Za-z]{3}$"))
            return (null, "currency must be an ISO 4217 code.");
        // "GBp" asks for pence; folding its case would accept a source that quotes pounds.
        if (!ProviderCurrencyCodes.TryNormalize(currency, out var requiredCurrency, out var currencyRefusal))
            return (null, currencyRefusal);

        var intended = HistoricalDataUse.Research;
        if (!string.IsNullOrWhiteSpace(use))
        {
            if (char.IsDigit(use.Trim()[0]) || HistoricalSourceResolver.ParseUse(use) is not { } parsedUse)
                return (null, "use must be research, backtest, display, redistribution or valuation.");
            intended = parsedUse;
        }

        var pins = string.IsNullOrWhiteSpace(pin)
            ? null
            : pin.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (pins is { Length: 0 })
            return (null, "Specify at least one pinned source or omit pin.");
        var policy = new HistoricalSourcePolicy { Use = use, Completeness = completeness };
        if (policy.Validate().FirstOrDefault() is { } problem)
            return (null, problem);
        if (pins is { Length: > 32 })
            return (null, "At most 32 sources may be pinned.");

        return (new HistoricalSourceRequirement(symbol.Trim(), start, end, basis,
            requiredCurrency, intended,
            string.IsNullOrWhiteSpace(market) ? null : market.Trim(), pins, HistoricalAcquisitionAdmission.Parse(completeness)), null);

        static bool TryDate(string? value, out DateOnly? date)
        {
            date = null;
            if (string.IsNullOrWhiteSpace(value))
                return true;
            if (!DateOnly.TryParseExact(value.Trim(), "yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture,
                    System.Globalization.DateTimeStyles.None, out var parsed))
                return false;
            date = parsed;
            return true;
        }
    }

    /// <summary>Retained revisions of one instance, including after it was disabled or removed.</summary>
    public async Task<DeclarativeConnectorRevisionsResponse> GetRevisionsAsync(
        string instanceId, IReadOnlyList<DeclarativeConnectorInstanceConfig>? configured, CancellationToken ct = default)
    {
        var id = RequireInstanceId(instanceId);
        var isConfigured = (configured ?? []).Any(c => string.Equals((c.InstanceId ?? string.Empty).Trim(), id, StringComparison.OrdinalIgnoreCase));
        var revisions = _evidence is null ? [] : await _evidence.GetRevisionsAsync(id, ct).ConfigureAwait(false);
        return new(id, isConfigured, _evidence is not null, revisions);
    }

    /// <summary>Newest retained receipts of one instance and the observation revisions among them.</summary>
    public async Task<DeclarativeConnectorReceiptsResponse> GetReceiptsAsync(
        string instanceId, string? symbol, int limit, CancellationToken ct = default)
    {
        var id = RequireInstanceId(instanceId);
        if (_evidence is null)
            return new(id, false, [], 0, []);
        var page = await _evidence.GetReceiptsAsync(id, string.IsNullOrWhiteSpace(symbol) ? null : symbol.Trim(), limit, ct).ConfigureAwait(false);
        return new(id, true, page.Receipts, page.UnverifiableEntries, DeclarativeConnectorEvidence.FindObservationRevisions(page.Receipts));
    }

    /// <summary>Largest preview request body (definition plus sample pages).</summary>
    public const int MaxPreviewBytes = 2 * 1024 * 1024;

    /// <summary>
    /// Runs a definition against sample responses through the production admission pipeline.
    /// Contacts no network, reads no secret, registers and retains nothing.
    /// </summary>
    public static Task<DeclarativeConnectorPreviewResult> PreviewAsync(
        DeclarativeConnectorPreviewRequest request, CancellationToken ct = default)
        => DeclarativeConnectorPreview.RunAsync(request, ct: ct);

    /// <summary>
    /// Health of every configured or retained-only instance, derived from retained receipts only.
    /// Disabled and removed instances are still assessed so their last known state stays visible.
    /// </summary>
    public async Task<DeclarativeConnectorHealthResponse> GetHealthAsync(
        IReadOnlyList<DeclarativeConnectorInstanceConfig>? configured,
        DateTimeOffset now,
        DeclarativeInstanceHealthOptions? options = null,
        CancellationToken ct = default)
    {
        options ??= DeclarativeInstanceHealthOptions.Default;
        var ids = (configured ?? [])
            .Select(static c => (c.InstanceId ?? string.Empty).Trim())
            .Where(static id => id.Length > 0)
            .ToList();
        if (_evidence is not null)
            ids.AddRange(await _evidence.GetInstanceIdsAsync(ct).ConfigureAwait(false));

        var assessments = new List<DeclarativeInstanceHealthAssessment>();
        foreach (var id in ids.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (!IsValidInstanceId(id))
                continue; // Rejected configuration is reported by the catalog, not assessed.
            assessments.Add(await AssessAsync(id, now, options, ct).ConfigureAwait(false));
        }

        return new(_evidence is not null, assessments
            .OrderBy(static a => a.Status switch { "failing" => 0, "degraded" => 1, "healthy" => 2, _ => 3 })
            .ThenBy(static a => a.InstanceId, StringComparer.Ordinal)
            .ToArray());
    }

    /// <summary>Health of one instance from its retained receipts.</summary>
    public Task<DeclarativeInstanceHealthAssessment> GetInstanceHealthAsync(
        string instanceId, DateTimeOffset now, DeclarativeInstanceHealthOptions? options = null, CancellationToken ct = default)
        => AssessAsync(RequireInstanceId(instanceId), now, options ?? DeclarativeInstanceHealthOptions.Default, ct);

    private async Task<DeclarativeInstanceHealthAssessment> AssessAsync(
        string id, DateTimeOffset now, DeclarativeInstanceHealthOptions options, CancellationToken ct)
    {
        if (_evidence is null)
            return DeclarativeInstanceHealth.Assess(id, [], now, options);
        var page = await _evidence.GetReceiptsAsync(id, null, options.Window, ct).ConfigureAwait(false);
        return DeclarativeInstanceHealth.Assess(id, page.Receipts, now, options, page.UnverifiableEntries);
    }

    private static bool IsValidInstanceId(string id)
    {
        var diagnostics = new List<DeclarativeConnectorDiagnostic>();
        DeclarativeConnectorDocument.ValidateIdentifier(id, "instanceId", diagnostics);
        return diagnostics.Count == 0;
    }

    private static string RequireInstanceId(string? instanceId)
    {
        var id = (instanceId ?? string.Empty).Trim();
        var diagnostics = new List<DeclarativeConnectorDiagnostic>();
        DeclarativeConnectorDocument.ValidateIdentifier(id, "instanceId", diagnostics);
        if (diagnostics.Count > 0)
            throw new ArgumentException(diagnostics[0].Message, nameof(instanceId));
        return id;
    }
}

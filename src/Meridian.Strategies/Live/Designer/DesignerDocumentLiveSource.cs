using Meridian.Backtesting.Sdk;
using Meridian.Contracts.Workstation;
using Meridian.Strategies.Interfaces;
using Meridian.Strategies.Services;
using Meridian.Strategies.Storage;
using Microsoft.Extensions.Logging;

namespace Meridian.Strategies.Live.Designer;

/// <summary>
/// Resolves promoted runs whose strategy is a Strategy Designer document, closing the
/// designer-strategy activation gap tracked by <c>PRD-020</c>.
/// </summary>
/// <remarks>
/// <para>
/// Before this source existed, <see cref="LiveStrategyCatalog"/> resolved only the two built-in
/// reference strategies and plugin assemblies, so a promoted designer run recorded governance and
/// then deferred forever. Registering this source as an <see cref="IBacktestStrategyLiveSource"/>
/// gives designer documents the same live path plugin strategies already had.
/// </para>
/// <para>
/// Resolution is fail-closed at every step: the document must exist, pass designer validation, and
/// compile to a <see cref="DesignerStrategyPlan"/> whose every construct has real live semantics.
/// Each refusal returns a reason the catalog surfaces through
/// <c>LiveTradingEngine.DeferAsync</c>, which records it as an operator-visible
/// <c>ActivationDeferred</c> lifecycle event on the run itself.
/// </para>
/// <para>
/// No arbitrary code executes here. Designer documents compile to a closed expression grammar
/// (<see cref="DesignerExpression"/>), so this path needs none of the process isolation
/// <c>PRD-012</c> requires for QuantLab's Roslyn scripting; documents that do carry free-form code
/// are refused and pointed at the plugin or QuantLab route instead.
/// </para>
/// </remarks>
public sealed class DesignerDocumentLiveSource : IBacktestStrategyLiveSource
{
    internal const string RetainedArtifactParameterKey = "meridian.retainedStrategyArtifactId";
    private readonly Meridian.Strategies.Artifacts.StrategyArtifactRegistry? _artifacts;
    /// <summary>Run parameter naming the designer document to activate.</summary>
    public const string DesignerDocumentParameterKey = "designerDocumentId";

    /// <summary>
    /// Run parameters naming the universe, in the order <c>LiveTradingEngine.ResolveUniverse</c>
    /// reads them.
    /// </summary>
    private static readonly string[] UniverseParameterKeys = ["symbols", "symbol"];

    private static readonly TimeSpan DefaultLoadTimeout = TimeSpan.FromSeconds(30);

    private readonly IStrategyDesignRepository? _repository;
    private readonly StrategyDesignService _designService;
    private readonly ILogger<DesignerDocumentLiveSource>? _logger;
    private readonly TimeSpan _loadTimeout;
    private readonly ScopedStrategyDesignStore? _scopedDesigns;

    /// <param name="repository">
    /// Design document store. Null on a host that composes the trading engine without the
    /// workstation design surfaces; designer-backed runs then defer with that as the stated
    /// reason rather than the source silently not being consulted.
    /// </param>
    /// <param name="designService">Normalization and validation shared with the designer endpoints.</param>
    /// <param name="logger">Optional logger.</param>
    /// <param name="loadTimeout">Bounds the bridged repository read; defaults to 30 seconds.</param>
    public DesignerDocumentLiveSource(
        IStrategyDesignRepository? repository,
        StrategyDesignService designService,
        ILogger<DesignerDocumentLiveSource>? logger = null,
        TimeSpan? loadTimeout = null,
        Meridian.Strategies.Artifacts.StrategyArtifactRegistry? artifacts = null,
        ScopedStrategyDesignStore? scopedDesigns = null)
    {
        _repository = repository;
        _designService = designService ?? throw new ArgumentNullException(nameof(designService));
        _logger = logger;
        _loadTimeout = loadTimeout is { } timeout && timeout > TimeSpan.Zero ? timeout : DefaultLoadTimeout;
        _scopedDesigns = scopedDesigns;
        _artifacts = artifacts;
    }

    /// <inheritdoc/>
    /// <inheritdoc/>
    public string? SelectorParameterKey => DesignerDocumentParameterKey;

    public bool TryCreate(
        LiveStrategyCreationContext context,
        out IBacktestStrategy? strategy,
        out string? failureReason)
    {
        ArgumentNullException.ThrowIfNull(context);
        strategy = null;
        failureReason = null;

        if (!TryResolveDocumentId(context, out var documentId))
        {
            // Not a designer-backed run. Stay silent so other fallbacks get their turn.
            return false;
        }

        var isVersioned = context.Parameters.ContainsKey(DesignerStrategyVersion.VersionKey);
        var hasArtifact = context.Parameters.TryGetValue(RetainedArtifactParameterKey, out var artifactId);
        if (hasArtifact && string.IsNullOrWhiteSpace(artifactId))
        {
            failureReason = "The Designer run has conflicting or incomplete retained strategy identity.";
            return false;
        }

        if ((hasArtifact && _artifacts is null) || (isVersioned && _scopedDesigns is null) ||
            (!hasArtifact && !isVersioned && _repository is null))
        {
            failureReason =
                $"Run references designer document '{documentId}', but no strategy design repository is " +
                "registered on this host, so the design cannot be loaded.";
            return false;
        }

        var document = LoadDocument(context, documentId, isVersioned, artifactId, out failureReason);
        if (document is null)
        {
            return false;
        }

        // Normalization, validation, and compilation are wrapped together because a malformed
        // stored document can make the shared design service throw rather than report -- duplicate
        // cell ids reach its ToDictionary, for one. An escape here would propagate out of
        // TryLaunchAsync and abort the whole startup resume sweep, so one unreadable design would
        // stop every other retained paper and live run from resuming. It becomes this run's
        // deferral reason instead.
        DesignerStrategyPlan? plan;
        try
        {
            var normalized = _designService.Normalize(document);

            if (isVersioned)
            {
                if (!DesignerStrategyVersion.Matches(normalized, context.Parameters))
                {
                    failureReason = "The retained Designer version does not match the approved executable inputs.";
                    return false;
                }

                if (!TryCreatePaperStrategy(normalized, _designService.Validate(normalized), out strategy, out failureReason)
                    || !TryVerifyUniverse(context, documentId, normalized, out failureReason))
                {
                    return false;
                }

                LogAuthoredCostsNotApplicable(normalized, documentId, context.StrategyId);
                return true;
            }

            if (!TryVerifyRevision(context, documentId, normalized, out failureReason))
            {
                _logger?.LogWarning(
                    "Designer document {DocumentId} failed revision verification for run {StrategyId}: {Reason}",
                    documentId,
                    context.StrategyId,
                    failureReason);
                return false;
            }

            var validation = _designService.Validate(normalized);

            if (!DesignerStrategyPlan.TryCompile(normalized, validation, out plan, out failureReason))
            {
                _logger?.LogWarning(
                    "Designer document {DocumentId} cannot be activated for run {StrategyId}: {Reason}",
                    documentId,
                    context.StrategyId,
                    failureReason);
                return false;
            }

            // Checked after compilation so a document the operator can still fix -- an unusable
            // symbol, an unsupported cell -- is reported as such, rather than as a mismatch
            // against a run parameter derived from that same document.
            if (!TryVerifyUniverse(context, documentId, normalized, out failureReason))
            {
                _logger?.LogWarning(
                    "Designer document {DocumentId} failed universe verification for run {StrategyId}: {Reason}",
                    documentId,
                    context.StrategyId,
                    failureReason);
                return false;
            }

            LogAuthoredCostsNotApplicable(normalized, documentId, context.StrategyId);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            failureReason =
                $"Designer document '{documentId}' could not be compiled: {ex.Message}. The stored design is " +
                "malformed; re-save it from the Strategy Builder before promoting a run against it.";
            _logger?.LogWarning(
                ex,
                "Designer document {DocumentId} threw while compiling for run {StrategyId}",
                documentId,
                context.StrategyId);
            return false;
        }

        strategy = new DesignerDocumentStrategy(plan!, _logger);
        failureReason = null;
        return true;
    }

    /// <summary>
    /// Authored limits bind in paper through the compiled strategy; authored costs cannot, because
    /// the paper gateway prices fills with the host paper cost model. Logged on every activation
    /// path so a paper run never looks as if it used the design's costs.
    /// </summary>
    private void LogAuthoredCostsNotApplicable(StrategyDesignDocument document, string documentId, string strategyId)
    {
        if (!DesignerAuthoredInputs.HasCostAssumptions(document))
            return;

        _logger?.LogInformation(
            "Designer document {DocumentId} authors cost assumptions for run {StrategyId}; they are not " +
            "applicable in paper, where fills use the host paper cost model",
            documentId,
            strategyId);
    }

    /// <summary>Compiles the same bounded closed-expression strategy for native replay and paper activation.</summary>
    public static bool TryCreatePaperStrategy(
        StrategyDesignDocument document,
        StrategyDesignValidationResult validation,
        out IBacktestStrategy? strategy,
        out string? reason)
    {
        strategy = null;
        if (!DesignerStrategyPlan.TryCompile(document, validation, out var plan, out reason))
            return false;

        if (plan!.Universe.Count != 1 || plan.Trade.Side != DesignerTradeSide.Long ||
            plan.Trade.SizingMethod != DesignerSizingMethod.FixedShares || plan.EntryGates.Count == 0 ||
            plan.RequiredFields.Any(static field => !string.Equals(field, "PRICE", StringComparison.OrdinalIgnoreCase)))
        {
            reason = "This Designer run requires one equity, a price filter, and fixed-share long sizing.";
            return false;
        }

        strategy = new DesignerDocumentStrategy(plan);
        return true;
    }

    /// <summary>
    /// A run is designer-backed when it names a document explicitly. The run's own strategy id is
    /// accepted as the document id only under the <c>strategy-design-</c> prefix the designer
    /// assigns, so an unrelated run id is never treated as a missing designer document and does
    /// not mask the catalog's own "no implementation registered" message.
    /// </summary>
    private static bool TryResolveDocumentId(LiveStrategyCreationContext context, out string documentId)
    {
        if (context.Parameters.TryGetValue(DesignerDocumentParameterKey, out var explicitId)
            && !string.IsNullOrWhiteSpace(explicitId))
        {
            documentId = explicitId.Trim();
            return true;
        }

        if (context.StrategyId.StartsWith("strategy-design-", StringComparison.OrdinalIgnoreCase))
        {
            documentId = context.StrategyId.Trim();
            return true;
        }

        documentId = string.Empty;
        return false;
    }

    /// <summary>
    /// Confirms the loaded document is the revision the run was promoted against.
    /// </summary>
    /// <remarks>
    /// The repository returns the latest saved revision for a document id, so without this an edit
    /// made after backtest or approval would silently become what the promoted run trades. The
    /// hash is required rather than optional: no designer run could activate before this change,
    /// so there is no earlier run to grandfather, and treating a missing hash as "trust it" would
    /// leave the governance hole open for exactly the runs that skip promotion.
    /// </remarks>
    /// <summary>
    /// Confirms the run trades the document's own universe.
    /// </summary>
    /// <remarks>
    /// The revision hash pins <em>what</em> the document says; the run's <c>symbols</c> parameter
    /// decides which names the engine actually feeds the strategy. They are set together when a
    /// designer backtest is promoted, but a run reaching this seam through another publication
    /// path can carry a valid hash against a narrowed or altered symbol list. The strategy would
    /// then simply skip the plan symbols the engine did not resolve, and a ranked or bounded
    /// document would select from a smaller universe than the one that was approved -- a different
    /// strategy wearing the approved one's revision.
    /// </remarks>
    private static bool TryVerifyUniverse(
        LiveStrategyCreationContext context,
        string documentId,
        StrategyDesignDocument normalized,
        out string? failureReason)
    {
        failureReason = null;
        var declared = UniverseParameterKeys
            .Select(key => context.Parameters.TryGetValue(key, out var value) ? value : null)
            .FirstOrDefault(static value => !string.IsNullOrWhiteSpace(value));
        if (string.IsNullOrWhiteSpace(declared))
        {
            // Not benign: LiveTradingEngine.ResolveUniverse falls back to the host's configured
            // DefaultSymbols and defers only when that is empty too, so a run without its own
            // universe would trade whatever the host happens to be configured with -- under this
            // document's revision, gates, and sizing.
            failureReason =
                $"Run '{context.StrategyId}' carries designer document '{documentId}' but names no universe. " +
                "Without one the engine falls back to the host's default symbols, which are not the universe this " +
                "document was approved with. Re-run and promote the design so the run carries its own universe.";
            return false;
        }

        // The engine splits this parameter on the same three separators, and the plan already
        // refuses symbols containing any of them.
        var runUniverse = declared
            .Split([',', ';', ' '], StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var documentUniverse = (normalized.Universe ?? Array.Empty<string>())
            .Where(static symbol => !string.IsNullOrWhiteSpace(symbol))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        if (runUniverse.SetEquals(documentUniverse))
        {
            return true;
        }

        failureReason =
            $"Run '{context.StrategyId}' names universe [{string.Join(", ", runUniverse.Order(StringComparer.OrdinalIgnoreCase))}] " +
            $"but designer document '{documentId}' at the approved revision declares " +
            $"[{string.Join(", ", documentUniverse.Order(StringComparer.OrdinalIgnoreCase))}]. Activating would trade " +
            "a different universe than the one the document was approved with. Re-run and promote the design so the " +
            "run carries its own universe.";
        return false;
    }

    private static bool TryVerifyRevision(
        LiveStrategyCreationContext context,
        string documentId,
        StrategyDesignDocument normalized,
        out string? failureReason)
    {
        if (!context.Parameters.TryGetValue(DesignerDocumentRevision.ParameterKey, out var approvedHash)
            || string.IsNullOrWhiteSpace(approvedHash))
        {
            failureReason =
                $"Run references designer document '{documentId}' but carries no " +
                $"'{DesignerDocumentRevision.ParameterKey}', so the engine cannot tell whether the stored design " +
                "is still the one that was backtested and approved. Re-run the design and promote it again.";
            return false;
        }

        var actualHash = DesignerDocumentRevision.ComputeHash(normalized);
        if (!string.Equals(actualHash, approvedHash.Trim(), StringComparison.OrdinalIgnoreCase))
        {
            failureReason =
                $"Designer document '{documentId}' has changed since this run was promoted (approved revision " +
                $"{Shorten(approvedHash)}, stored revision {Shorten(actualHash)}). Re-run the backtest and promote " +
                "the current design rather than activating an unapproved revision.";
            return false;
        }

        failureReason = null;
        return true;
    }

    private static string Shorten(string hash) =>
        hash.Length <= 12 ? hash : string.Concat(hash.AsSpan(0, 12), "...");

    private StrategyDesignDocument? LoadDocument(
        LiveStrategyCreationContext context, string documentId, bool isVersioned, string? artifactId,
        out string? failureReason)
    {
        try
        {
            // The catalog contract is synchronous and sits on the promotion path, so the async
            // repository read is bridged here under an explicit timeout: a stalled store must
            // defer the run with a reason, never hold the launch loop open indefinitely.
            using var timeout = new CancellationTokenSource(_loadTimeout);

            // WaitAsync enforces the bound even when a repository implementation ignores the token:
            // cancelling a token cannot stop a delegate that has already started, so relying on
            // cooperative cancellation alone would let a stalled store block the promotion path
            // and the startup resume sweep indefinitely.
            var document = Task.Run(
                    async () =>
                    {
                        if (artifactId is not null)
                            return await LoadArtifactDocumentAsync(context, documentId, isVersioned, artifactId, timeout.Token)
                                .ConfigureAwait(false);

                        return isVersioned
                            ? await LoadScopedRevisionAsync(context, documentId, timeout.Token).ConfigureAwait(false)
                            : await _repository!.GetAsync(documentId, timeout.Token).ConfigureAwait(false);
                    },
                    CancellationToken.None)
                .WaitAsync(_loadTimeout)
                .GetAwaiter()
                .GetResult();

            if (document is null || !string.Equals(document.DocumentId, documentId, StringComparison.Ordinal))
            {
                failureReason =
                    $"Designer document '{documentId}' was not found in the strategy design repository. " +
                    "Save the design before promoting a run that references it.";
                return null;
            }

            failureReason = null;
            return document;
        }
        catch (Exception ex) when (ex is OperationCanceledException or TimeoutException)
        {
            failureReason =
                $"Loading designer document '{documentId}' exceeded {_loadTimeout.TotalSeconds:F0}s; " +
                "the run stays deferred rather than activating without its design.";
            _logger?.LogWarning(
                "Timed out loading designer document {DocumentId} after {TimeoutSeconds}s",
                documentId,
                _loadTimeout.TotalSeconds);
            return null;
        }
        catch (Exception ex)
        {
            failureReason = $"Designer document '{documentId}' could not be loaded: {ex.Message}";
            _logger?.LogWarning(ex, "Failed to load designer document {DocumentId}", documentId);
            return null;
        }
    }

    private async Task<StrategyDesignDocument?> LoadArtifactDocumentAsync(
        LiveStrategyCreationContext context, string documentId, bool isVersioned, string artifactId,
        CancellationToken ct)
    {
        var artifact = await _artifacts!.GetAsync(artifactId, ct).ConfigureAwait(false);
        if (artifact is null)
            return null;
        if (artifact.Route != Meridian.Strategies.Artifacts.StrategyAuthoringRoute.Designer ||
            !string.Equals(artifact.StrategyId, context.StrategyId, StringComparison.Ordinal))
            throw new InvalidOperationException("The retained artifact belongs to a different strategy or authoring route.");
        if (!isVersioned)
        {
            if (artifact.Parameters.ContainsKey(DesignerStrategyVersion.VersionKey))
                throw new InvalidOperationException("The scoped Designer artifact requires its retained version and paper authority.");
            return artifact.DesignerDocument;
        }

        // A digest does not grant access to a draft. Resolve the current saved revision inside
        // the run's tenant/company scope and require both retained identities to describe it.
        var document = await LoadScopedRevisionAsync(context, documentId, ct).ConfigureAwait(false);
        if (document is null)
            return null;
        if (!context.Parameters.TryGetValue(DesignerStrategyVersion.VersionKey, out var version) ||
            !Meridian.Contracts.Integrity.Sha256Digest.IsCanonical(version) ||
            !context.Parameters.TryGetValue(DesignerStrategyVersion.RealismKey, out var realismHash) ||
            !Meridian.Contracts.Integrity.Sha256Digest.IsCanonical(realismHash))
            throw new InvalidOperationException("The scoped Designer version or execution settings are missing.");
        var expected = artifact with
        {
            SourceRevision = DesignerDocumentRevision.ComputeHash(document),
            Parameters = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                [DesignerStrategyVersion.VersionKey] = version,
                [DesignerStrategyVersion.RealismKey] = realismHash
            },
            Universe = document.Universe,
            DataDependency = document.DatasetReference,
            RiskLimits = DesignerAuthoredInputs.ToRiskLimitMap(document),
            DesignerDocument = document
        };
        if (!string.Equals(expected.ComputeId(), artifactId, StringComparison.Ordinal))
            throw new InvalidOperationException("The retained artifact conflicts with the scoped Designer version or executable inputs.");
        return document;
    }

    private async Task<StrategyDesignDocument?> LoadScopedRevisionAsync(
        LiveStrategyCreationContext context, string documentId, CancellationToken ct)
    {
        var scope = new StrategyRunReadScope(
            context.Parameters.GetValueOrDefault(DesignerStrategyVersion.TenantKey),
            context.Parameters.GetValueOrDefault(DesignerStrategyVersion.CompanyKey));
        if (!string.Equals(context.StrategyId, DesignerStrategyVersion.ComputeStrategyId(scope, documentId), StringComparison.Ordinal))
            throw new InvalidOperationException("The Designer strategy identity differs from its retained tenant and company scope.");
        var latest = await _scopedDesigns!.GetAsync(scope, documentId, revision: null, ct).ConfigureAwait(false);
        if (latest is null)
            return null;

        if (!string.Equals(latest.Revision, context.Parameters.GetValueOrDefault(DesignerStrategyVersion.DraftRevisionKey),
                StringComparison.Ordinal))
            throw new InvalidOperationException("The saved design changed after review. Backtest the current revision.");

        return latest;
    }
}

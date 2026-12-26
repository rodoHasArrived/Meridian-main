using System.Collections.Immutable;
using System.Globalization;
using System.Text.Json;
using Meridian.Contracts.AccountingSystem;
using Meridian.Contracts.FundStructure;
using Meridian.Contracts.Ledger;
using Meridian.Contracts.Services;
using Meridian.Contracts.Tenancy;
using Meridian.Contracts.Workstation;
using Meridian.Ledger;
using Meridian.Reporting;
using Meridian.Storage.Ledger;

namespace Meridian.Ui.Shared.Services;

public sealed record ReportingAuthoritativeSourceCapture(
    ReportingAuthoritativeSourceCheckpoint Checkpoint,
    ImmutableArray<IReadOnlyDictionary<string, string>> DatasetRows,
    ReportingCertifiedLedgerPresentationInput? CertifiedLedgerPresentation = null);

/// <summary>
/// Template identity supplied by the governed certification/revalidation path when an
/// authoritative source capture may require template-specific presentation evidence.
/// </summary>
public sealed record ReportingAuthoritativeSourceCaptureIntent(
    string TemplateId)
{
    public bool RequiresCertifiedLedgerPresentation { get; init; }

    public static ReportingAuthoritativeSourceCaptureIntent FromTemplate(
        ReportingTemplateMetadata template)
    {
        ArgumentNullException.ThrowIfNull(template);
        return new ReportingAuthoritativeSourceCaptureIntent(template.TemplateId)
        {
            RequiresCertifiedLedgerPresentation =
                template.Family == ReportingTemplateFamily.CapitalAccountStatement
        };
    }
}

/// <summary>
/// Durable, server-owned source boundary used by certification. Implementations must return the
/// exact rows represented by the checkpoint hash; callers cannot contribute or replace rows.
/// </summary>
public interface IReportingAuthoritativeSource
{
    ValueTask<ReportingAuthoritativeSourceCapture> CaptureAsync(
        ReportingRunParametersDto parameters,
        ReportAccessQueryContext accessContext,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Captures the same template-neutral authoritative checkpoint while also retaining any
    /// explicitly required template presentation evidence. Existing sources that do not provide
    /// template-specific presentations retain their normal capture behavior.
    /// </summary>
    ValueTask<ReportingAuthoritativeSourceCapture> CaptureAsync(
        ReportingRunParametersDto parameters,
        ReportAccessQueryContext accessContext,
        ReportingAuthoritativeSourceCaptureIntent intent,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(intent);
        return CaptureAsync(parameters, accessContext, cancellationToken);
    }
}

/// <summary>
/// Indicates that an authoritative source required for reporting is unavailable.
/// </summary>
public class ReportingAuthoritativeSourceUnavailableException : InvalidOperationException
{
    public ReportingAuthoritativeSourceUnavailableException(string message) : base(message)
    {
    }
}

/// <summary>
/// Captures an immutable as-of view from the durable ledger journal. Tenant ownership, fund
/// structure, organization, book, period, accounting basis, currency, selected dimensions, and
/// line-level dimensional stamps are all verified before a checkpoint is issued.
/// </summary>
public sealed partial class LedgerReportingAuthoritativeSource : IReportingAuthoritativeSource
{
    private const string SourceKind = "durable-ledger-journal";

    private readonly ILedgerJournalStore _journalStore;
    private readonly IFundProfileTenancyRegistry _tenancyRegistry;
    private readonly IFundStructureService _fundStructure;
    private readonly TimeProvider _timeProvider;
    private readonly CapitalCallNoticeSourceValidator? _capitalCallNotices;

    public LedgerReportingAuthoritativeSource(
        ILedgerJournalStore journalStore,
        IFundProfileTenancyRegistry tenancyRegistry,
        IFundStructureService fundStructure,
        TimeProvider? timeProvider = null,
        ILedgerTaxLotDisposalHistory? taxLotDisposalHistory = null,
        ILedgerOpenLotSuccessorHistory? openLotSuccessorHistory = null,
        CapitalCallNoticeSourceValidator? capitalCallNotices = null)
    {
        _journalStore = journalStore ?? throw new ArgumentNullException(nameof(journalStore));
        _tenancyRegistry = tenancyRegistry ?? throw new ArgumentNullException(nameof(tenancyRegistry));
        _fundStructure = fundStructure ?? throw new ArgumentNullException(nameof(fundStructure));
        _timeProvider = timeProvider ?? TimeProvider.System;
        _capitalCallNotices = capitalCallNotices;

        // The optional history arguments are retained for caller compatibility. Certified relief and
        // corporate-action successor evidence must come from the atomic reporting snapshot seam,
        // never a later independent read.
        _ = taxLotDisposalHistory;
        _ = openLotSuccessorHistory;
    }

    public ValueTask<ReportingAuthoritativeSourceCapture> CaptureAsync(
        ReportingRunParametersDto parameters,
        ReportAccessQueryContext accessContext,
        CancellationToken cancellationToken = default) =>
        CaptureCoreAsync(parameters, accessContext, intent: null, cancellationToken);

    public ValueTask<ReportingAuthoritativeSourceCapture> CaptureAsync(
        ReportingRunParametersDto parameters,
        ReportAccessQueryContext accessContext,
        ReportingAuthoritativeSourceCaptureIntent intent,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(intent);
        if (string.IsNullOrWhiteSpace(intent.TemplateId))
        {
            throw new ArgumentException(
                "A governed template identity is required for a template-scoped authoritative capture.",
                nameof(intent));
        }

        return CaptureCoreAsync(parameters, accessContext, intent, cancellationToken);
    }

    private async ValueTask<ReportingAuthoritativeSourceCapture> CaptureCoreAsync(
        ReportingRunParametersDto parameters,
        ReportAccessQueryContext accessContext,
        ReportingAuthoritativeSourceCaptureIntent? intent,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(parameters);
        ArgumentNullException.ThrowIfNull(accessContext);
        RequireBoundAccess(accessContext);
        ValidateParameterEnums(parameters);
        var isStatementControl = ReportingCertifiedLedgerPresentationBinding.IsStatementControlTemplate(intent?.TemplateId);
        if (isStatementControl && !ReportingCertifiedLedgerPresentationBinding.IsPrimaryDocumentFormat(parameters.OutputFormat))
            throw Unavailable("Select PDF, XLSX, or Client Package for the Financial Statement Control Pack.");
        var isCapitalCallNotice = string.Equals(intent?.TemplateId,
            CapitalCallNoticeReportingService.TemplateId, StringComparison.OrdinalIgnoreCase);
        if (isCapitalCallNotice)
        {
            if (_capitalCallNotices is null)
                throw Unavailable("The retained capital-call notice authority is not configured.");
            await _capitalCallNotices.ValidateAsync(parameters, accessContext, cancellationToken).ConfigureAwait(false);
        }

        var tenantId = accessContext.TenantId!.Trim();
        var companyId = accessContext.CompanyId!.Trim();
        var fundId = Require(parameters.Scope.FundProfileId, "fund profile");
        var ownership = await _tenancyRegistry.ResolveAsync(fundId, cancellationToken).ConfigureAwait(false)
            ?? throw Unavailable($"Fund profile '{fundId}' has no durable tenant ownership record.");
        if (!ownership.IsHeldBy(tenantId)
            || !SameRequired(ownership.CompanyId, companyId))
        {
            throw new UnauthorizedAccessException(
                $"Fund profile '{fundId}' is not owned by the authenticated tenant and company.");
        }

        var book = await ResolveBookAsync(parameters, fundId, cancellationToken).ConfigureAwait(false);
        var basis = MapAccountingBasis(parameters.AccountingBasis);
        if (book.AccountingBasis != basis)
        {
            throw Unavailable(
                $"Ledger book '{book.LedgerBookId:D}' uses {book.AccountingBasis}, not requested basis {basis}.");
        }

        if (!string.Equals(book.BaseCurrency, parameters.PresentationCurrency.Trim(), StringComparison.OrdinalIgnoreCase))
        {
            throw Unavailable(
                $"Presentation currency '{parameters.PresentationCurrency}' requires an authoritative FX snapshot; ledger book '{book.LedgerBookId:D}' is '{book.BaseCurrency}' and no FX source was certified.");
        }

        var cutoffUtc = EndOfUtcDate(parameters.AsOfDate);
        var graph = await _fundStructure.GetOrganizationStructureAsync(
            new OrganizationStructureQuery(
                ActiveOnly: true,
                AsOf: cutoffUtc),
            cancellationToken).ConfigureAwait(false);
        var organization = ResolveOrganization(graph, book.FundStructureNodeId);
        if (!string.Equals(organization.BaseCurrency, parameters.PresentationCurrency.Trim(), StringComparison.OrdinalIgnoreCase))
        {
            throw Unavailable(
                $"Presentation currency '{parameters.PresentationCurrency}' does not match authoritative organization currency '{organization.BaseCurrency}', and no FX snapshot was certified.");
        }

        ValidateSelectedScope(parameters, graph, book.FundStructureNodeId, organization.OrganizationId);
        var period = await ResolvePeriodAsync(parameters, book, cancellationToken).ConfigureAwait(false);
        ValidatePeriod(parameters, period, book);

        var requiredDimensions = BuildRequiredDimensions(parameters, fundId, book.LedgerBookId, organization.OrganizationId);
        var populationDimensions = new LedgerLineDimensionSet(
            FundId: fundId,
            OrganizationId: requiredDimensions.OrganizationId,
            BookId: book.LedgerBookId.ToString("D"));
        var populationQuery = new LedgerJournalEntryQuery(
            LedgerBookId: book.LedgerBookId,
            LineDimensions: populationDimensions,
            // The store filters by when a journal occurred. Read far enough to include an evening fill whose
            // trade date is the as-of day; RemoveLaterAccountingDates then drops what belongs to a later day.
            OccurredTo: JournalAccountingDate.LatestOccurrence(parameters.AsOfDate));
        IReadOnlyList<LedgerJournalEntryRecord> records;
        IReadOnlyList<LedgerTaxLotDisposalHistoryRecord>? retainedTaxHistory = null;
        IReadOnlyList<AtomicTaxLotJournalResult>? retainedSuccessorHistory = null;
        try
        {
            if (_journalStore is ILedgerReportingSnapshotSource snapshotSource)
            {
                var captured = await snapshotSource.CaptureReportingSnapshotAsync(populationQuery, period.PeriodId, cancellationToken)
                    .ConfigureAwait(false);
                records = captured.Journals;
                retainedTaxHistory = captured.TaxLotDisposalHistory;
                retainedSuccessorHistory = captured.OpenLotSuccessorHistory;
                period = captured.Period
                    ?? throw Unavailable("The reporting snapshot did not retain its accounting period authority.");
                ValidatePeriod(parameters, period, book);
            }
            else
            {
                throw Unavailable(
                    "Certified reporting requires a ledger reporting snapshot authority that captures journals, accounting period, and tax-lot history together.");
            }
        }
        catch (NotSupportedException exception)
        {
            throw Unavailable(
                $"The configured ledger journal store cannot provide an authoritative scoped as-of snapshot: {exception.Message}");
        }
        catch (Exception exception) when (exception is not ReportingAuthoritativeSourceUnavailableException
            && exception is LedgerValidationException or ArgumentException or InvalidOperationException or JsonException)
        {
            throw Unavailable($"The authoritative ledger reporting snapshot is unavailable: {exception.Message}");
        }

        if (parameters.Finality == ReportingFinalityDto.Final && _journalStore is IExternalGlConfirmationGate confirmation)
        {
            try
            {
                await confirmation.RequireConfirmationAsync(book.LedgerBookId, period.PeriodId, cancellationToken).ConfigureAwait(false);
            }
            catch (LedgerPeriodTransitionException exception)
            {
                throw Unavailable(exception.Message);
            }
        }

        cancellationToken.ThrowIfCancellationRequested();
        (records, retainedTaxHistory, retainedSuccessorHistory) = RemoveLaterAccountingDates(
            parameters.AsOfDate, records, retainedTaxHistory, retainedSuccessorHistory);
        var orderedHistory = records
            .OrderBy(static record => record.GlobalSequence)
            .ThenBy(static record => record.Entry.JournalEntryId)
            .ToImmutableArray();
        var statementControl = isStatementControl
            ? await ResolveStatementControlScopeAsync(parameters, book, period, cutoffUtc, orderedHistory,
                tenantId, companyId, cancellationToken).ConfigureAwait(false)
            : null;
        var (ledger, journalCount, activityRows, successorJournals) = PreparePopulation(
            orderedHistory, period, book, basis, parameters.AsOfDate, requiredDimensions, retainedSuccessorHistory, cancellationToken);
        var (rows, corporateActionLotReports) = RetainOpenLotSuccessorEvidence(
            activityRows, successorJournals, book, period, tenantId, companyId, fundId, retainedSuccessorHistory);
        if (isCapitalCallNotice)
            CapitalCallNoticeSourceValidator.ValidateRows(parameters, rows);
        if (parameters.Finality == ReportingFinalityDto.Final
            && rows.IsDefaultOrEmpty)
        {
            throw Unavailable(
                "Final reporting is blocked because the exact fund/book/period/basis/as-of source contains no ledger rows.");
        }

        ReportingRetainedLedgerPopulation retainedPopulation;
        LedgerFinancialReportPack? canonicalReportPack;
        ReportingLedgerPopulationSnapshot populationSnapshot;
        try
        {
            populationSnapshot = BuildLedgerPopulationSnapshot(
                parameters, new LedgerAmountScopeDto(tenantId, companyId, fundId, book.LedgerBookId, period.PeriodId),
                book, period, cutoffUtc, requiredDimensions, orderedHistory, retainedTaxHistory,
                corporateActionLotReports, statementControl, cancellationToken);
            // Every capture binds report amounts, even when its format has no document
            // presentation. Use the ledger validated from this exact history for both.
            var pack = populationSnapshot.BuildReportPack(ledger);
            canonicalReportPack = ReportingCertifiedLedgerPresentationBinding.IsRequired(intent, parameters.OutputFormat)
                ? pack
                : null;
            populationSnapshot = populationSnapshot with
            {
                PeriodVersion = period.Version,
                DatasetRows = rows,
                ReportAmounts = ReportAmountBindingBuilder.Build(populationSnapshot, pack)
            };
            retainedPopulation = populationSnapshot.Retain();
        }
        catch (LedgerValidationException exception) when (isStatementControl)
        {
            throw Unavailable($"Financial statement controls did not pass: {exception.Message}");
        }
        var highestSequence = retainedPopulation.HighestGlobalSequence;
        var capturedAtUtc = _timeProvider.GetUtcNow().ToUniversalTime();
        var sourceId = $"ledger:{book.LedgerBookId:D}:{period.PeriodId:D}";
        var checkpoint = new ReportingAuthoritativeSourceCheckpoint(
            SourceKind, sourceId, tenantId, organization.OrganizationId.ToString("D"), companyId,
            fundId, book.LedgerBookId.ToString("D"), period.PeriodId.ToString("D"), basis.ToString(),
            parameters.AsOfDate, cutoffUtc, highestSequence, journalCount, rows.Length,
            "", "", capturedAtUtc, [])
        {
            LedgerPopulation = retainedPopulation
        };
        var checkpointHash = populationSnapshot.ComputeCheckpointHash(checkpoint);
        var checkpointId = ReportingRetainedLedgerPopulationValidation.BuildCheckpointId(checkpointHash);
        var evidence = ImmutableArray.CreateBuilder<string>();
        evidence.Add($"reporting-source-checkpoint:{checkpointId}:{checkpointHash}");
        evidence.Add(
            $"ledger-source:{tenantId}:{organization.OrganizationId:D}:{companyId}:{fundId}:{book.LedgerBookId:D}:{period.PeriodId:D}:{basis}:{parameters.AsOfDate:yyyy-MM-dd}");
        evidence.Add($"ledger-sequence:{highestSequence.ToString(CultureInfo.InvariantCulture)}");
        evidence.Add($"ledger-rows:{rows.Length.ToString(CultureInfo.InvariantCulture)}");
        evidence.Add($"ledger-population:{retainedPopulation.SnapshotId}:{retainedPopulation.ContentHashSha256}");
        foreach (var successorHash in rows.Where(static row => row.ContainsKey("openLotSuccessorEvidenceHash"))
                     .Select(static row => row["openLotSuccessorEvidenceHash"]).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal))
            evidence.Add($"open-lot-successor-evidence:{successorHash}");
        if (canonicalReportPack is not null)
        {
            evidence.Add(ReportingCertifiedLedgerPresentationBinding.BuildEvidenceId(canonicalReportPack));
        }
        checkpoint = checkpoint with
        {
            CheckpointId = checkpointId,
            CheckpointHash = checkpointHash,
            EvidenceIds = evidence.ToImmutable()
        };
        var presentation = canonicalReportPack is null
            ? null
            : new ReportingCertifiedLedgerPresentationInput(
                checkpointId,
                checkpointHash,
                DeterministicReportingCertifiedArtifactProducer.ComputeCertifiedRowsHash(rows),
                canonicalReportPack);
        return new ReportingAuthoritativeSourceCapture(checkpoint, rows, presentation);
    }

    private static ReportingLedgerPopulationSnapshot BuildLedgerPopulationSnapshot(
        ReportingRunParametersDto parameters,
        LedgerAmountScopeDto scope,
        LedgerBookRecord book,
        LedgerAccountingPeriod period,
        DateTimeOffset cutoffUtc,
        LedgerLineDimensionSet selectedDimensions,
        ImmutableArray<LedgerJournalEntryRecord> orderedHistory,
        IReadOnlyList<LedgerTaxLotDisposalHistoryRecord>? retainedTaxHistory,
        ImmutableArray<CanonicalCorporateActionLotReport> corporateActionLotReports,
        StatementControlScope? statementControl,
        CancellationToken cancellationToken)
    {
        var fundId = scope.FundProfileId;
        var periodStart = StartOfUtcDate(statementControl?.PeriodStart ?? period.StartDate);
        var periodEnd = EndOfUtcDate(period.EndDate);
        var lockedPeriod = parameters.Finality == ReportingFinalityDto.Final
            ? new LockedAccountingPeriod(
                new LedgerBookKey(fundId, book.LedgerBookId.ToString("D")),
                period.PeriodId.ToString("D"),
                periodStart,
                periodEnd,
                period.ClosedAt ?? periodEnd,
                "accounting-close",
                "Durable hard close retained for certified reporting.")
            : null;
        var generatedAtUtc = period.ClosedAt?.ToUniversalTime() ?? cutoffUtc;
        var reportRequest = new LedgerReportPackRequest(
            reportId:
                $"ledger-report-pack-{book.LedgerBookId:N}-{period.PeriodId:N}-{parameters.AsOfDate:yyyyMMdd}",
            fundId,
            period.PeriodId.ToString("D"),
            periodStart,
            periodEnd,
            cutoffUtc,
            book.BaseCurrency,
            generatedBy: "meridian-reporting-authority",
            generatedAtUtc,
            lockedPeriod,
            lineDimensions: selectedDimensions)
        {
            StatementControl = statementControl?.Definition
        };

        // The pack's tax-lot artifact has always accepted relief projections but never been given
        // any, so it shipped as a header with no rows. Rebuilding them from retained disposal
        // history against the same journals this checkpoint was taken over is what makes the
        // realized-gain and wash-sale columns report real numbers.
        var taxLotReliefProjections = BuildTaxLotReliefProjections(
                book.LedgerBookId,
                orderedHistory,
                book.BaseCurrency,
                retainedTaxHistory,
                cancellationToken);

        return new ReportingLedgerPopulationSnapshot(scope, reportRequest,
            orderedHistory, taxLotReliefProjections.ToImmutableArray())
        {
            CorporateActionLotReports = corporateActionLotReports,
            ComparativeClose = statementControl?.ComparativeClose,
            PlacesFillsByTradeDate = orderedHistory.Any(static record => JournalAccountingDate.DiffersFromUtcDay(record.Entry))
        };
    }

    /// <summary>
    /// Rebuilds realized-gain relief projections for the disposals recorded against
    /// <paramref name="journals"/>. A disposal whose retained economics cannot produce a well-formed
    /// projection blocks capture until its canonical acquisition evidence and economics reconcile.
    /// </summary>
    private static IReadOnlyList<LedgerTaxLotReliefProjection> BuildTaxLotReliefProjections(
        Guid ledgerBookId,
        IReadOnlyList<LedgerJournalEntryRecord> journals,
        string functionalCurrency,
        IReadOnlyList<LedgerTaxLotDisposalHistoryRecord>? retainedTaxHistory,
        CancellationToken cancellationToken)
    {
        if (journals.Count == 0)
        {
            return [];
        }
        cancellationToken.ThrowIfCancellationRequested();
        if (retainedTaxHistory is null)
        {
            if (journals.Any(record => record.Entry.Lines.Any(line =>
                line.Dimensions?.InstrumentId is not null || line.Dimensions?.PositionId is not null ||
                line.Account.Name == LedgerAccounts.RealizedGain.Name || line.Account.Name == LedgerAccounts.RealizedLoss.Name)))
                throw Unavailable("Certified investment reporting requires journal and tax-lot history captured together by the ledger reporting snapshot authority.");
            return [];
        }
        var disposals = retainedTaxHistory;

        if (disposals.Count == 0)
        {
            return [];
        }

        var journalsById = journals.ToDictionary(static record => record.Entry.JournalEntryId, static record => record.Entry);

        var projections = new List<LedgerTaxLotReliefProjection>(disposals.Count);
        foreach (var disposal in disposals)
        {
            if (!journalsById.TryGetValue(disposal.JournalEntryId, out var entry))
                throw Unavailable("Retained tax-lot disposal is outside the certified journal scope.");
            try
            {
                projections.Add(CanonicalDisposalHistoryProjector.Project(disposal, entry, ledgerBookId, functionalCurrency));
            }
            catch (Exception exception) when (exception is LedgerValidationException or ArgumentException or InvalidOperationException)
            {
                throw Unavailable($"Tax-lot disposal '{disposal.MutationBatchId:D}' blocks canonical reporting: {exception.Message}");
            }
        }

        return projections;
    }

    private async Task<LedgerBookRecord> ResolveBookAsync(
        ReportingRunParametersDto parameters,
        string fundId,
        CancellationToken cancellationToken)
    {
        if (parameters.LedgerBook.LedgerBookId is { } bookId)
        {
            if (bookId == Guid.Empty)
            {
                throw Unavailable("The selected ledger book id is empty.");
            }

            var book = await _journalStore.GetLedgerBookAsync(bookId, cancellationToken).ConfigureAwait(false)
                ?? throw Unavailable($"Ledger book '{bookId:D}' was not found in the durable ledger store.");
            return EnsureBookFund(book, fundId);
        }

        var code = Require(parameters.LedgerBook.LedgerBookCode, "ledger book id or code");
        var books = await _journalStore.ListLedgerBooksAsync(
            fundProfileId: fundId,
            ct: cancellationToken).ConfigureAwait(false);
        var matches = books.Where(book =>
                string.Equals(book.LedgerBookId.ToString("D"), code, StringComparison.OrdinalIgnoreCase)
                || string.Equals(book.DisplayName, code, StringComparison.OrdinalIgnoreCase))
            .ToArray();
        if (matches.Length != 1)
        {
            throw Unavailable(
                $"Ledger book selector '{code}' resolved {matches.Length} durable books for fund '{fundId}'; an exact unique book is required.");
        }

        return EnsureBookFund(matches[0], fundId);
    }

    private async Task<LedgerAccountingPeriod> ResolvePeriodAsync(
        ReportingRunParametersDto parameters,
        LedgerBookRecord book,
        CancellationToken cancellationToken)
    {
        var requested = Require(parameters.PeriodId, "accounting period");
        if (Guid.TryParse(requested, out var periodId))
        {
            var period = await _journalStore.GetPeriodAsync(periodId, cancellationToken).ConfigureAwait(false)
                ?? throw Unavailable($"Accounting period '{periodId:D}' was not found in the durable ledger store.");
            return period;
        }

        var periods = await _journalStore.ListPeriodsAsync(
            ledgerBookId: book.LedgerBookId,
            ct: cancellationToken).ConfigureAwait(false);
        var matches = periods.Where(period =>
                string.Equals(period.Label, requested, StringComparison.OrdinalIgnoreCase)
                || string.Equals(
                    $"{period.FiscalYear.ToString(CultureInfo.InvariantCulture)}-{period.PeriodNo.ToString("00", CultureInfo.InvariantCulture)}",
                    requested,
                    StringComparison.Ordinal))
            .ToArray();
        if (matches.Length != 1)
        {
            throw Unavailable(
                $"Accounting period selector '{requested}' resolved {matches.Length} durable periods for ledger book '{book.LedgerBookId:D}'; an exact unique period is required.");
        }

        return matches[0];
    }

    private static LedgerBookRecord EnsureBookFund(LedgerBookRecord book, string fundId)
    {
        if (!string.Equals(book.FundProfileId, fundId, StringComparison.Ordinal))
        {
            throw Unavailable(
                $"Ledger book '{book.LedgerBookId:D}' belongs to fund '{book.FundProfileId}', not requested fund '{fundId}'.");
        }

        return book;
    }

    internal static OrganizationSummaryDto ResolveOrganization(
        OrganizationStructureGraphDto graph,
        Guid scopedNodeId)
    {
        ArgumentNullException.ThrowIfNull(graph);
        if (!graph.Nodes.Any(node => node.NodeId == scopedNodeId))
        {
            throw Unavailable(
                $"Fund-structure node '{scopedNodeId:D}' was not found in the authoritative as-of structure graph.");
        }

        var nodes = graph.Nodes.ToDictionary(static node => node.NodeId);
        var parentLinks = graph.OwnershipLinks
            .GroupBy(static link => link.ChildNodeId)
            .ToDictionary(static group => group.Key, static group => group.Select(static link => link.ParentNodeId).ToArray());
        var pending = new Queue<Guid>();
        var visited = new HashSet<Guid>();
        var organizations = new HashSet<Guid>();
        pending.Enqueue(scopedNodeId);
        while (pending.TryDequeue(out var nodeId))
        {
            if (!visited.Add(nodeId))
            {
                continue;
            }

            if (nodes.TryGetValue(nodeId, out var node) && node.Kind == FundStructureNodeKindDto.Organization)
            {
                organizations.Add(node.NodeId);
            }

            if (parentLinks.TryGetValue(nodeId, out var parents))
            {
                foreach (var parent in parents)
                {
                    pending.Enqueue(parent);
                }
            }
        }

        if (organizations.Count != 1)
        {
            throw Unavailable(
                $"Fund-structure node '{scopedNodeId:D}' resolves {organizations.Count} authoritative organizations; exactly one is required.");
        }

        var organizationId = organizations.Single();
        return graph.Organizations.SingleOrDefault(organization => organization.OrganizationId == organizationId)
            ?? throw Unavailable(
                $"Organization '{organizationId:D}' has no authoritative organization summary.");
    }

    private static void ValidateSelectedScope(
        ReportingRunParametersDto parameters,
        OrganizationStructureGraphDto graph,
        Guid bookNodeId,
        Guid organizationId)
    {
        var expectedKind = parameters.Scope.EntityScopeKind switch
        {
            ReportingEntityScopeKindDto.Entity => FundStructureNodeKindDto.Entity,
            ReportingEntityScopeKindDto.Portfolio => FundStructureNodeKindDto.InvestmentPortfolio,
            ReportingEntityScopeKindDto.Investor => FundStructureNodeKindDto.Client,
            _ => (FundStructureNodeKindDto?)null
        };
        var selectedId = parameters.Scope.EntityScopeKind switch
        {
            ReportingEntityScopeKindDto.Entity => parameters.Scope.EntityId,
            ReportingEntityScopeKindDto.Portfolio => parameters.Scope.PortfolioId,
            ReportingEntityScopeKindDto.Investor => parameters.Scope.InvestorId,
            _ => null
        };

        if (expectedKind is null)
        {
            if (parameters.ConsolidationLevel != ReportingConsolidationLevelDto.Fund)
            {
                throw Unavailable(
                    $"Consolidation level '{parameters.ConsolidationLevel}' requires a matching entity, portfolio, or investor scope.");
            }
            return;
        }

        if (parameters.ConsolidationLevel.ToString() != parameters.Scope.EntityScopeKind.ToString())
        {
            throw Unavailable(
                $"Consolidation level '{parameters.ConsolidationLevel}' does not match selected scope '{parameters.Scope.EntityScopeKind}'.");
        }

        var selected = Require(selectedId, parameters.Scope.EntityScopeKind.ToString());
        if (!Guid.TryParse(selected, out var selectedNodeId))
        {
            // Investor and external portfolio identifiers may be ledger-native rather than graph
            // GUIDs. Their exact membership is still enforced by the mandatory line dimension.
            return;
        }

        var selectedNode = graph.Nodes.SingleOrDefault(node => node.NodeId == selectedNodeId)
            ?? throw Unavailable(
                $"Selected {parameters.Scope.EntityScopeKind} '{selected}' is not present in the authoritative as-of structure graph.");
        if (selectedNode.Kind != expectedKind)
        {
            throw Unavailable(
                $"Selected scope '{selected}' is {selectedNode.Kind}, not expected {expectedKind}.");
        }

        var organizationNode = graph.Nodes.SingleOrDefault(node =>
            node.NodeId == organizationId && node.Kind == FundStructureNodeKindDto.Organization)
            ?? throw Unavailable($"Organization '{organizationId:D}' is absent from the authoritative graph.");
        _ = organizationNode;
        if (!SharesAncestor(graph, selectedNodeId, organizationId)
            || (graph.Nodes.Single(node => node.NodeId == bookNodeId).Kind == FundStructureNodeKindDto.Fund
                && !SharesAncestor(graph, selectedNodeId, bookNodeId)))
        {
            throw Unavailable(
                $"Selected scope '{selected}' is not a member of the authoritative ledger-book fund branch.");
        }
    }

    private static bool SharesAncestor(
        OrganizationStructureGraphDto graph,
        Guid nodeId,
        Guid requiredAncestorId)
    {
        var parentLinks = graph.OwnershipLinks
            .GroupBy(static link => link.ChildNodeId)
            .ToDictionary(static group => group.Key, static group => group.Select(static link => link.ParentNodeId).ToArray());
        var pending = new Queue<Guid>();
        var visited = new HashSet<Guid>();
        pending.Enqueue(nodeId);
        while (pending.TryDequeue(out var current))
        {
            if (!visited.Add(current))
            {
                continue;
            }
            if (current == requiredAncestorId)
            {
                return true;
            }
            if (parentLinks.TryGetValue(current, out var parents))
            {
                foreach (var parent in parents)
                {
                    pending.Enqueue(parent);
                }
            }
        }
        return false;
    }

    private static void ValidatePeriod(
        ReportingRunParametersDto parameters,
        LedgerAccountingPeriod period,
        LedgerBookRecord book)
    {
        if (period.LedgerBookId != book.LedgerBookId)
        {
            throw Unavailable(
                $"Accounting period '{period.PeriodId:D}' is not bound to ledger book '{book.LedgerBookId:D}'.");
        }
        if (parameters.AsOfDate < period.StartDate || parameters.AsOfDate > period.EndDate)
        {
            throw Unavailable(
                $"As-of date '{parameters.AsOfDate:yyyy-MM-dd}' is outside accounting period '{period.PeriodId:D}' ({period.StartDate:yyyy-MM-dd} through {period.EndDate:yyyy-MM-dd}).");
        }
        if (parameters.Finality == ReportingFinalityDto.Final
            && !string.Equals(period.Status, "HardClosed", StringComparison.OrdinalIgnoreCase))
        {
            throw Unavailable(
                $"Final reporting is blocked because accounting period '{period.PeriodId:D}' is '{period.Status}', not HardClosed.");
        }
        if (parameters.Finality == ReportingFinalityDto.Final && !parameters.IncludeEvidenceAppendix)
        {
            throw Unavailable("Final reporting requires the immutable evidence appendix output.");
        }
    }

    private static LedgerLineDimensionSet BuildRequiredDimensions(
        ReportingRunParametersDto parameters,
        string fundId,
        Guid ledgerBookId,
        Guid organizationId)
    {
        var dimensions = parameters.Scope.Dimensions;
        EnsureOptionalMatches(dimensions?.FundId, fundId, "fund dimension");
        EnsureOptionalMatches(dimensions?.BookId, ledgerBookId.ToString("D"), "book dimension");
        EnsureOptionalMatches(dimensions?.OrganizationId, organizationId.ToString("D"), "organization dimension");

        var entityId = parameters.Scope.EntityScopeKind == ReportingEntityScopeKindDto.Entity
            ? Require(parameters.Scope.EntityId, "entity id")
            : dimensions?.EntityId;
        var portfolioId = parameters.Scope.EntityScopeKind == ReportingEntityScopeKindDto.Portfolio
            ? Require(parameters.Scope.PortfolioId, "portfolio id")
            : dimensions?.PortfolioId;
        var investorId = parameters.Scope.EntityScopeKind == ReportingEntityScopeKindDto.Investor
            ? Require(parameters.Scope.InvestorId, "investor id")
            : dimensions?.InvestorId;

        return new LedgerLineDimensionSet(
            fundId,
            entityId,
            dimensions?.SleeveId,
            dimensions?.StrategyId,
            investorId,
            dimensions?.CapitalAccountId,
            dimensions?.InstrumentId,
            dimensions?.TaxLotId,
            dimensions?.CostCenterId,
            dimensions?.CounterpartyId,
            dimensions?.ExternalGlDimensions,
            organizationId.ToString("D"),
            portfolioId,
            ledgerBookId.ToString("D"),
            dimensions?.AccountId,
            dimensions?.CustomerId,
            dimensions?.VendorId,
            dimensions?.ProjectId)
        {
            PositionId = dimensions?.PositionId,
            IntercompanyAgreementId = dimensions?.IntercompanyAgreementId,
            IntercompanyAgreementVersion = dimensions?.IntercompanyAgreementVersion
        };
    }

    /// <summary>
    /// Drops the journals of the read's extra day, and fills dated to a later session, with their tax-lot
    /// history. A journal past the requested bound is kept so the population check refuses it.
    /// </summary>
    private static (IReadOnlyList<LedgerJournalEntryRecord>, IReadOnlyList<LedgerTaxLotDisposalHistoryRecord>?,
        IReadOnlyList<AtomicTaxLotJournalResult>?) RemoveLaterAccountingDates(
        DateOnly asOfDate,
        IReadOnlyList<LedgerJournalEntryRecord> records,
        IReadOnlyList<LedgerTaxLotDisposalHistoryRecord>? taxHistory,
        IReadOnlyList<AtomicTaxLotJournalResult>? successorHistory)
    {
        var latest = JournalAccountingDate.LatestOccurrence(asOfDate);
        var later = records.Where(record => record.Entry.Timestamp <= latest && JournalAccountingDate.For(record.Entry) > asOfDate)
            .Select(static record => record.Entry.JournalEntryId).ToHashSet();
        return later.Count == 0
            ? (records, taxHistory, successorHistory)
            : (records.Where(record => !later.Contains(record.Entry.JournalEntryId)).ToArray(),
                taxHistory?.Where(item => !later.Contains(item.JournalEntryId)).ToArray(),
                successorHistory?.Where(item => !later.Contains(item.Journal.Entry.JournalEntryId)).ToArray());
    }

    // The complete as-of journals establish balances and provenance. Only matching lines of
    // the selected period become dataset rows, never a partial journal posted to the ledger.
    private static (IReadOnlyLedger Ledger, int JournalCount,
        ImmutableArray<IReadOnlyDictionary<string, string>> Rows,
        IReadOnlyDictionary<Guid, LedgerJournalEntryRecord> SuccessorJournals) PreparePopulation(
        ImmutableArray<LedgerJournalEntryRecord> orderedHistory,
        LedgerAccountingPeriod period,
        LedgerBookRecord book,
        AccountingBasisKindDto basis,
        DateOnly asOfDate,
        LedgerLineDimensionSet requiredDimensions,
        IReadOnlyList<AtomicTaxLotJournalResult>? retainedSuccessorHistory,
        CancellationToken cancellationToken)
    {
        var ledger = new Meridian.Ledger.Ledger();
        var journalCount = 0;
        var successorJournals = new Dictionary<Guid, LedgerJournalEntryRecord>();
        var receiptIds = retainedSuccessorHistory is { Count: > 0 }
            ? retainedSuccessorHistory.Select(static batch => batch.Journal.Entry.JournalEntryId).ToHashSet()
            : null;
        var rows = ImmutableArray.CreateBuilder<IReadOnlyDictionary<string, string>>();
        var selectedLines = new List<LedgerEntry>();
        var baseCurrency = book.BaseCurrency.Trim();
        long previousSequence = 0;
        foreach (var record in orderedHistory)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (record.AccountingBasis != basis || JournalAccountingDate.For(record.Entry) > asOfDate
                || record.PeriodId == Guid.Empty || record.GlobalSequence <= previousSequence)
            {
                throw Unavailable(
                    $"Ledger journal record '{record.Entry.JournalEntryId:D}' is outside the canonical book/basis/as-of presentation checkpoint or has an invalid sequence.");
            }
            previousSequence = record.GlobalSequence;
            var currentPeriod = record.PeriodId == period.PeriodId;
            var isSuccessor = record.Entry.Metadata.Tags?.ContainsKey(CanonicalOpenLotSuccessorEvidence.InstructionFingerprintTag) == true;

            foreach (var line in record.Entry.Lines)
            {
                var dimensions = line.Dimensions
                    ?? throw Unavailable(
                        $"Ledger line '{line.EntryId:D}' lacks the immutable dimensional scope required for certified reporting.");
                EnsureRequiredMatches(dimensions.FundId, requiredDimensions.FundId!, line.EntryId, "fund");
                EnsureRequiredMatches(dimensions.OrganizationId, requiredDimensions.OrganizationId!, line.EntryId, "organization");
                EnsureRequiredMatches(dimensions.BookId, requiredDimensions.BookId!, line.EntryId, "book");
                if (line.Currency is { } currency
                    && !string.Equals(currency.FunctionalCurrency, baseCurrency, StringComparison.OrdinalIgnoreCase))
                    throw Unavailable($"Ledger line '{line.EntryId:D}' uses functional currency '{currency.FunctionalCurrency}', not certified book currency '{book.BaseCurrency}'.");

                if ((currentPeriod || isSuccessor) && MatchesSelectedDimensions(dimensions, requiredDimensions))
                    selectedLines.Add(line);
            }

            try
            {
                ledger.Post(JournalAccountingDate.PlaceOnAccountingDate(record.Entry));
            }
            catch (LedgerValidationException exception)
            {
                throw Unavailable(
                    $"Ledger journal record '{record.Entry.JournalEntryId:D}' cannot be replayed into the canonical client presentation: {exception.Message}");
            }

            if (selectedLines.Count == 0)
                continue;

            // Report evidence spans periods and requires the whole transfer. Also check any
            // receipt attached to an untagged activity journal so it cannot be silently ignored.
            if (isSuccessor && selectedLines.Count != record.Entry.Lines.Count)
                throw Unavailable("A corporate-action journal crosses the selected report-pack dimensions.");
            if (isSuccessor || receiptIds?.Contains(record.Entry.JournalEntryId) == true)
                successorJournals.Add(record.Entry.JournalEntryId, record);

            if (currentPeriod)
            {
                journalCount++;
                selectedLines.Sort(static (left, right) => left.EntryId.CompareTo(right.EntryId));
                foreach (var line in selectedLines)
                    rows.Add(BuildRow(record, line, book, period, requiredDimensions));
            }
            selectedLines.Clear();
        }

        return (ledger, journalCount, rows.ToImmutable(), successorJournals);
    }

    private static bool MatchesSelectedDimensions(
        LedgerLineDimensionSet actual,
        LedgerLineDimensionSet expected) =>
        MatchesOptional(actual.EntityId, expected.EntityId)
        && MatchesOptional(actual.SleeveId, expected.SleeveId)
        && MatchesOptional(actual.StrategyId, expected.StrategyId)
        && MatchesOptional(actual.InvestorId, expected.InvestorId)
        && MatchesOptional(actual.CapitalAccountId, expected.CapitalAccountId)
        && MatchesOptional(actual.TaxLotId, expected.TaxLotId)
        && MatchesOptional(actual.CostCenterId, expected.CostCenterId)
        && MatchesOptional(actual.CounterpartyId, expected.CounterpartyId)
        && MatchesOptional(actual.PortfolioId, expected.PortfolioId)
        && MatchesOptional(actual.AccountId, expected.AccountId)
        && MatchesOptional(actual.CustomerId, expected.CustomerId)
        && MatchesOptional(actual.VendorId, expected.VendorId)
        && MatchesOptional(actual.ProjectId, expected.ProjectId)
        && (expected.InstrumentId is null || actual.InstrumentId == expected.InstrumentId)
        && (expected.PositionId is null || actual.PositionId == expected.PositionId)
        && (expected.IntercompanyAgreementId is null || actual.IntercompanyAgreementId == expected.IntercompanyAgreementId)
        && (expected.IntercompanyAgreementVersion is null || actual.IntercompanyAgreementVersion == expected.IntercompanyAgreementVersion)
        && expected.ExternalGlDimensions.All(pair =>
            actual.ExternalGlDimensions.TryGetValue(pair.Key, out var value)
            && string.Equals(value?.Trim(), pair.Value?.Trim(), StringComparison.OrdinalIgnoreCase));

    private static bool MatchesOptional(string? actual, string? expected) =>
        string.IsNullOrWhiteSpace(expected)
        || string.Equals(actual?.Trim(), expected.Trim(), StringComparison.Ordinal);

    private static IReadOnlyDictionary<string, string> BuildRow(
        LedgerJournalEntryRecord record,
        LedgerEntry line,
        LedgerBookRecord book,
        LedgerAccountingPeriod period,
        LedgerLineDimensionSet scope)
    {
        var dimensions = line.Dimensions!;
        var row = new SortedDictionary<string, string>(StringComparer.Ordinal)
        {
            ["account"] = line.Account.Name,
            ["accountType"] = line.Account.AccountType.ToString(),
            ["accountingBasis"] = record.AccountingBasis.ToString(),
            ["accountingPeriodId"] = period.PeriodId.ToString("D"),
            ["aggregateId"] = record.AggregateId.ToString("D"),
            ["bookId"] = scope.BookId!,
            ["companyFundId"] = scope.FundId!,
            ["credit"] = line.Credit.ToString("G29", CultureInfo.InvariantCulture),
            // The monetary columns are functional amounts, even when the originating
            // transaction used another currency. Legacy legs inherit the certified book.
            ["currency"] = line.Currency?.FunctionalCurrency ?? book.BaseCurrency.Trim().ToUpperInvariant(),
            ["debit"] = line.Debit.ToString("G29", CultureInfo.InvariantCulture),
            ["description"] = record.Entry.Description,
            ["entryId"] = line.EntryId.ToString("D"),
            ["fundId"] = scope.FundId!,
            ["globalSequence"] = record.GlobalSequence.ToString(CultureInfo.InvariantCulture),
            ["journalEntryId"] = record.Entry.JournalEntryId.ToString("D"),
            ["netAmount"] = (line.Debit - line.Credit).ToString("G29", CultureInfo.InvariantCulture),
            ["organizationId"] = scope.OrganizationId!,
            ["periodId"] = period.PeriodId.ToString("D"),
            ["postingKind"] = record.PostingKind.ToString(),
            ["recordedAtUtc"] = record.CreatedAt.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture),
            ["timestampUtc"] = record.Entry.Timestamp.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture)
        };
        AddOptional(row, "symbol", line.Account.Symbol);
        AddOptional(row, "financialAccountId", line.Account.FinancialAccountId);
        AddOptional(row, "accountId", dimensions.AccountId);
        AddOptional(row, "activityType", record.Entry.Metadata.ActivityType);
        AddOptional(row, "accountingPolicyId", record.AccountingPolicyId);
        AddOptional(row, "accountingPolicyVersion", record.AccountingPolicyVersion);
        if (line.Currency is { } currency)
        {
            row["transactionCurrency"] = currency.TransactionCurrency;
            row["transactionDebit"] = currency.TransactionDebit.ToString("G29", CultureInfo.InvariantCulture);
            row["transactionCredit"] = currency.TransactionCredit.ToString("G29", CultureInfo.InvariantCulture);
            row["fxRateToFunctional"] = currency.FxRateToFunctional.ToString("G29", CultureInfo.InvariantCulture);
        }
        AddOptional(row, "entityId", dimensions.EntityId);
        AddOptional(row, "portfolioId", dimensions.PortfolioId);
        AddOptional(row, "investorId", dimensions.InvestorId);
        AddOptional(row, "sleeveId", dimensions.SleeveId);
        AddOptional(row, "strategyId", dimensions.StrategyId);
        AddOptional(row, "capitalAccountId", dimensions.CapitalAccountId);
        AddOptional(row, "instrumentId", dimensions.InstrumentId?.ToString("D"));
        AddOptional(row, "positionId", dimensions.PositionId?.ToString("D"));
        AddOptional(row, "intercompanyAgreementId", dimensions.IntercompanyAgreementId?.ToString("D"));
        AddOptional(row, "intercompanyAgreementVersion", dimensions.IntercompanyAgreementVersion?.ToString(System.Globalization.CultureInfo.InvariantCulture));
        AddOptional(row, "taxLotId", dimensions.TaxLotId);
        AddOptional(row, "costCenterId", dimensions.CostCenterId);
        AddOptional(row, "counterpartyId", dimensions.CounterpartyId);
        AddOptional(row, "sourceEventId", record.SourceEventId?.ToString("D"));
        AddOptional(row, "sourceJournalEntryId", record.SourceJournalEntryId?.ToString("D"));
        AddOptional(row, "ruleId", record.RuleId);
        AddOptional(row, "ruleVersion", record.RuleVersion);
        foreach (var external in dimensions.ExternalGlDimensions.OrderBy(static pair => pair.Key, StringComparer.Ordinal))
        {
            row[$"externalGl.{external.Key}"] = external.Value;
        }
        return row;
    }

    private static void ValidateParameterEnums(ReportingRunParametersDto parameters)
    {
        if (!Enum.IsDefined(parameters.Scope.EntityScopeKind)
            || !Enum.IsDefined(parameters.AccountingBasis)
            || !Enum.IsDefined(parameters.ConsolidationLevel)
            || !Enum.IsDefined(parameters.OutputFormat)
            || !Enum.IsDefined(parameters.Finality))
        {
            throw Unavailable("Reporting parameters contain an unsupported enum value.");
        }
        if (string.IsNullOrWhiteSpace(parameters.PresentationCurrency))
        {
            throw Unavailable("A presentation currency is required for authoritative reporting.");
        }
    }

    private static AccountingBasisKindDto MapAccountingBasis(ReportingAccountingBasisDto basis) => basis switch
    {
        ReportingAccountingBasisDto.Gaap => AccountingBasisKindDto.Gaap,
        ReportingAccountingBasisDto.Tax => AccountingBasisKindDto.Tax,
        ReportingAccountingBasisDto.Cash => AccountingBasisKindDto.Cash,
        ReportingAccountingBasisDto.Statutory => AccountingBasisKindDto.Statutory,
        _ => AccountingBasisKindDto.Primary
    };

    private static DateTimeOffset EndOfUtcDate(DateOnly date) =>
        new(date.ToDateTime(TimeOnly.MaxValue, DateTimeKind.Utc), TimeSpan.Zero);

    private static DateTimeOffset StartOfUtcDate(DateOnly date) =>
        new(date.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc), TimeSpan.Zero);

    private static void RequireBoundAccess(ReportAccessQueryContext accessContext)
    {
        if (!accessContext.RequireBoundScope
            || string.IsNullOrWhiteSpace(accessContext.ActorPrincipalId)
            || string.IsNullOrWhiteSpace(accessContext.TenantId)
            || string.IsNullOrWhiteSpace(accessContext.CompanyId))
        {
            throw new UnauthorizedAccessException(
                "A server-bound actor, tenant, and company are required for authoritative reporting.");
        }
    }

    private static void EnsureOptionalMatches(string? value, string expected, string label)
    {
        if (!string.IsNullOrWhiteSpace(value) && !string.Equals(value.Trim(), expected, StringComparison.Ordinal))
        {
            throw Unavailable($"Requested {label} '{value}' does not match authoritative value '{expected}'.");
        }
    }

    private static void EnsureRequiredMatches(string? value, string expected, Guid lineId, string label)
    {
        if (string.IsNullOrWhiteSpace(value) || !string.Equals(value.Trim(), expected, StringComparison.Ordinal))
        {
            throw Unavailable(
                $"Ledger line '{lineId:D}' {label} dimension '{value ?? "<missing>"}' does not match certified value '{expected}'.");
        }
    }

    private static bool SameRequired(string? left, string right) =>
        !string.IsNullOrWhiteSpace(left)
        && string.Equals(left.Trim(), right, StringComparison.Ordinal);

    private static string Require(string? value, string label)
    {
        var normalized = value?.Trim();
        return string.IsNullOrWhiteSpace(normalized)
            ? throw Unavailable($"Authoritative reporting requires the {label}.")
            : normalized;
    }

    private static void AddOptional(IDictionary<string, string> row, string key, string? value)
    {
        if (!string.IsNullOrWhiteSpace(value))
        {
            row[key] = value.Trim();
        }
    }

    private static ReportingAuthoritativeSourceUnavailableException Unavailable(string message) => new(message);
}

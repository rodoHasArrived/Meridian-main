using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using Meridian.Contracts.Api;
using Meridian.Contracts.Tenancy;
using Meridian.Contracts.Workstation;
using Meridian.Execution.Services;
using Meridian.Execution.Events;
using Meridian.Identity.Auth;
using Meridian.Ledger;
using Meridian.Storage.Ledger;
using Meridian.Strategies.Interfaces;
using Meridian.Strategies.Models;
using Meridian.Strategies.Services;
using Meridian.Strategies.Storage;
using Meridian.Ui.Shared.Services;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;

namespace Meridian.Ui.Shared.Endpoints;

[JsonSourceGenerationOptions(JsonSerializerDefaults.Web)]
[JsonSerializable(typeof(StrategyAccountingEvidenceDto))]
[JsonSerializable(typeof(string[]))]
internal sealed partial class AccountingEvidenceJson : JsonSerializerContext;

public static partial class WorkstationEndpoints
{
    private static readonly byte[] CursorKey = RandomNumberGenerator.GetBytes(32);

    private static void MapAccountingEvidence(RouteGroupBuilder group, JsonSerializerOptions options)
    {
        group.MapGet(WorkstationSubroute(UiApiRoutes.RunsAccountingEvidence),
            (string runId, HttpContext context) => ReadAccountingEvidenceAsync(runId, context, options))
            .WithName("GetStrategyAccountingEvidence")
            .Produces<StrategyAccountingEvidenceDto>()
            .Produces(400).Produces(403).Produces(404).Produces(409).Produces(503)
            .RequireWorkstationTenantCompanyScope()
            .RequireAnyPermission(UserPermission.ViewStrategies, UserPermission.ManageStrategies);
    }

    private static async Task<IResult> ReadAccountingEvidenceAsync(string runId, HttpContext context, JsonSerializerOptions options)
    {
        context.Response.Headers.CacheControl = "private, no-store";
        if (!EndpointAuthorization.TryResolveActor(context, out _)
            || context.Items.ContainsKey(ApiKeyMiddleware.ApiKeyPrincipalKey)
            || context.Items.ContainsKey(LoginSessionMiddleware.AnonymousPrincipalKey)
            || !EndpointAuthorization.HasPermission(context, UserPermission.ViewTrades))
            return EndpointHelpers.Forbidden();

        var services = context.RequestServices;
        var ct = context.RequestAborted;
        var scope = ResolveStrategyRunReadScope(context);
        var clock = services.GetService<TimeProvider>() ?? TimeProvider.System;
        var query = context.Request.Query;
        if (query.Any(q => q.Value.Count != 1 || string.IsNullOrWhiteSpace(q.Value[0])
            || q.Key is not ("asOf" or "observationId" or "take" or "cursor" or "statementRunId" or "statementRunIds" or "discoverStatements")))
            return Results.BadRequest();
        if (query.ContainsKey("statementRunId") && query.ContainsKey("statementRunIds"))
            return Results.BadRequest();
        var statement = query["statementRunId"].FirstOrDefault();
        var selection = query["statementRunIds"].FirstOrDefault();
        var discover = query.ContainsKey("discoverStatements");
        if (discover && (query["discoverStatements"] != "true" || statement is not null || selection is not null || query.ContainsKey("asOf")))
            return Results.BadRequest();
        if (!StrategyStatementEvidence.TrySelectIds(statement, selection, out var statements)
            || statements.Length > 0 && query.ContainsKey("asOf"))
            return Results.BadRequest();
        var take = 50;
        if (query.ContainsKey("take") && (!int.TryParse(query["take"], out take) || take is < 1 or > 100))
            return Results.BadRequest();
        var raw = query["asOf"].FirstOrDefault();
        DateTimeOffset? cut = null;
        if (raw is not null)
        {
            if (!DateTimeOffset.TryParseExact(raw, ["yyyy-MM-dd'T'HH:mm:ss.FFFFFFFzzz", "yyyy-MM-dd'T'HH:mm:ss.FFFFFFF'Z'"],
                CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var instant) || instant > clock.GetUtcNow())
                return Results.BadRequest();
            cut = instant;
        }
        if (services.GetService<StrategyRunReadService>() is not { } reader)
            return Results.StatusCode(503);
        var run = await reader
            .GetAuthorizedRunAsync(runId, scope, ct).ConfigureAwait(false);
        if (run is null || run.RunId != runId || run.RunType is not (RunType.Live or RunType.Paper)
            || run.FundAccountId is not { } account || account == Guid.Empty)
            return Results.NotFound();
        try
        {
            var (alias, legacy) = PostedStrategyRunLedgerSource.ReadScopeBinding(run, "accountScopeId", "accountId");
            var (_, opaqueBook) = PostedStrategyRunLedgerSource.ReadScopeBinding(run, "ledgerBookId", "bookId", "ledgerBookScopeId", "bookScopeId");
            if (legacy || opaqueBook || alias.HasValue && alias != account)
                return Results.NotFound();
        }
        catch (InvalidDataException)
        {
            return Results.NotFound();
        }
        // Check the configured paper restriction without constructing an OMS, gateway or publisher.
        if (services.GetService<Meridian.Execution.OrderManagementSystemOptions>()?.PaperIntentScope is { } paper
            && (paper.FundAccountId != account || !await ExecutionEndpoints.CanAccessScopedPaperBookAsync(
                context, paper, UserPermission.ViewTrades).ConfigureAwait(false)))
            return Results.NotFound();
        if (await ExecutionEndpoints.CheckExecutionAccountAsync(account, UserPermission.ViewTrades,
            context, options, requireScopedDecision: true).ConfigureAwait(false) is not null)
            return Results.NotFound();

        var observationId = query["observationId"].FirstOrDefault();
        StrategyRunObservationDto? observation = null;
        if (observationId is not null)
        {
            if (cut is null)
                return Results.BadRequest();
            if (services.GetService<IStrategyRunObservationStore>() is not JsonlStrategyRunObservationStore store)
                return Results.StatusCode(503);
            var load = await store.ReadSnapshotAsync(runId, ct).ConfigureAwait(false);
            var matches = load.Observations.Where(o => o.ObservationId == observationId).ToArray();
            if (load.UnreadableLines != 0 || matches.Length != 1 || !matches[0].ObservedAt.EqualsExact(cut.Value))
                return Results.NotFound();
            observation = matches[0];
        }

        var started = clock.GetUtcNow();
        var snapshot = services.GetService<ExecutionJournalView>() is { } view
            ? await view.ReadAsync(account, cut, ct).ConfigureAwait(false) : null;
        var orders = snapshot is null ? [] : StrategyAccountingInvestigation.Admitted(run, snapshot, ct)
            .GroupBy(o => (o.OrderId, o.AttemptId)).Where(g => g.Count() == 1).Select(g => g.Single())
            .OrderByDescending(o => o.CreatedAt).ThenBy(o => o.AttemptId, StringComparer.Ordinal)
            .ThenBy(o => o.OrderId, StringComparer.Ordinal).ThenBy(o => o.Scope, StringComparer.Ordinal).ToArray();

        // Only the durable OMS population is paged. A host restart or any new account event expires the cursor.
        string Cursor(int position)
        {
            string?[] binding = [scope.TenantId, scope.CompanyId, runId, run.StrategyId, run.StrategyArtifactId,
                account.ToString("N"), run.RunType.ToString(), raw, observationId, discover ? "@discovery-v1" : statements.Length == 0 ? null : string.Join(",", statements), snapshot?.Instance.ToString("N"),
                snapshot?.Revision.ToString(CultureInfo.InvariantCulture), take.ToString(CultureInfo.InvariantCulture),
                position.ToString(CultureInfo.InvariantCulture)];
            var bytes = JsonSerializer.SerializeToUtf8Bytes(binding, AccountingEvidenceJson.Default.StringArray!);
            return $"{position}.{Convert.ToHexString(HMACSHA256.HashData(CursorKey, bytes))}";
        }
        var start = 0;
        if (query["cursor"].FirstOrDefault() is { } token && (!int.TryParse(token.Split('.')[0], out start)
            || start < 1 || start >= orders.Length || token != Cursor(start)))
            return Results.Conflict();

        var page = new List<StrategyAttemptEvidence>();
        var count = 0;
        foreach (var order in orders.Skip(start).Take(take))
        {
            ct.ThrowIfCancellationRequested();
            var row = StrategyAccountingInvestigation.Project(order);
            if (count + row.Fills.Count > 500)
                break;
            page.Add(row);
            count += row.Fills.Count;
        }
        var next = start + page.Count;
        var ended = clock.GetUtcNow();
        List<StrategyEvidenceCoverage> coverage =
        [
            new("Orders", snapshot is null ? "NotChecked" : "Partial",
                snapshot is null ? "Durable snapshot unavailable or over limit." :
                "Admitted attempts only, across retained activations. Provider activity excluded. Earlier history may be missing.", started, ended),
            new("Statements", "NotChecked", "No verified attempt allocation. Provider matches and case status cannot establish settlement.", ended, ended)
        ];
        var (references, commissions, changing, allocations) = await CurrentJournalContextAsync(context, run, scope, page,
            cut is null ? snapshot : null, statements, discover, orders.Skip(start).Take(page.Count).ToArray()).ConfigureAwait(false);
        coverage[1] = new("Statements", allocations.Count > 0 ? "Partial" : "NotChecked",
            allocations.Count > 0 ? "Selected retained trade comparisons only. Fees, other statements and settlement remain unverified."
                : "No verified statement allocation for this selection. Settlement remains unknown.", ended, clock.GetUtcNow());
        if (changing)
            coverage.Add(new("Current commission receipts", "NotChecked",
                "Evidence changed during this read. Refresh to investigate.", ended, clock.GetUtcNow()));
        if (commissions.Count > 0)
            coverage.Add(new("Current commission receipts", "Partial",
                "Uncorrected synthetic USD share fills only. Compacted acknowledgements remain unknown. Statement coverage is independent.",
                ended, clock.GetUtcNow()));
        var checkedHandoff = page.Any(o => o.Fills.Any(f => f.CurrentHandoff is not null)) || commissions.Any(c => c.AttemptId != null);
        coverage.Add(new("Handoff", checkedHandoff ? "Partial" : "NotChecked",
            checkedHandoff ? "Current posting receipts only. Unlisted fills and missing publisher snapshots remain unverified."
                : "No verified current handoff for this selection. Acknowledgement unknown.", ended, clock.GetUtcNow()));
        coverage.Add(new("Current ledger", references.Count == 0 ? "NotChecked" : "Partial",
            "Run references only. Attempt ownership, effective balances and historical booking remain unverified.", ended, clock.GetUtcNow()));
        ApplyCommissionEvidence(page, commissions);
        var result = new StrategyAccountingEvidenceDto(runId, run.StrategyId, run.RunType.ToString(), account,
            run.StrategyArtifactId, raw, observationId, observation?.ActivationId, observation?.Sequence, coverage,
            page, references, next < orders.Length ? Cursor(next) : null)
        { CurrentCommissions = commissions, StatementAllocations = allocations };
        var bytes = JsonSerializer.SerializeToUtf8Bytes(result, AccountingEvidenceJson.Default.StrategyAccountingEvidenceDto);
        return bytes.Length > 1_048_576 ? Results.StatusCode(503) : Results.Bytes(bytes, "application/json");
    }

    private static async Task<(IReadOnlyList<StrategyJournalReference>, IReadOnlyList<StrategyCommissionEvidence>, bool, IReadOnlyList<StrategyStatementAllocation>)> CurrentJournalContextAsync(HttpContext context,
        StrategyRunEntry run, StrategyRunReadScope scope, List<StrategyAttemptEvidence> page, ExecutionAttemptSnapshot? snapshot, string[] statements, bool discover, JournalOrder[] admitted)
    {
        var ct = context.RequestAborted;
        var ids = page.SelectMany(o => o.Fills).Select(f => f.FillId).OfType<Guid>().ToHashSet();
        if (ids.Count == 0 || !LedgerEndpoints.HasLedgerReadPermission(context))
            return ([], [], false, []);
        try
        {
            var services = context.RequestServices;
            if (services.GetService<ILedgerJournalStore>() is not PostgresLedgerJournalStore ledger)
                return ([], [], false, []);
            var resolver = new PostedStrategyRunLedgerSource(ledger, services.GetService<IFundProfileTenancyRegistry>());
            var book = await resolver.ResolveBookAsync(run, scope, ct).ConfigureAwait(false);
            if (book is null || await LedgerEndpoints.ResolveAccessiblePreparationBookAsync(context, book.LedgerBookId)
                .ConfigureAwait(false) is not { } allowed || allowed.FundProfileId != book.FundProfileId)
                return ([], [], false, []);
            var passive = snapshot != null && run.RunType == RunType.Paper && ids.Count <= 50
                ? services.GetService<TradeFillInvestigation>() : null;
            var before = passive is null ? null : await passive.CaptureAsync(book.LedgerBookId, book.FundStructureNodeId,
                run.StrategyId, run.RunId, ids, ct).ConfigureAwait(false);
            var postings = await LedgerExecutionPostings.ReadBatchAsync(ledger, book.LedgerBookId,
                page.Select(o => o.OrderId).ToArray(), ids, ct).ConfigureAwait(false);
            var periods = new HashSet<Guid>();
            var refs = new List<StrategyJournalReference>();
            foreach (var posting in postings)
            {
                var record = posting.Record;
                var entry = record.Entry;
                var m = entry.Metadata;
                if (m.FillId is not { } fill || !ids.Contains(fill)
                    || !LedgerRunAttribution.TryGetTrustedRunId(m, out var trusted) || trusted != run.RunId)
                    continue;
                if (record.AccountingBasis != book.AccountingBasis || m.StrategyId != run.StrategyId
                    || !Guid.TryParse(m.FinancialAccountId, out var owner) || owner != book.FundStructureNodeId
                    || entry.Lines.Any(l => !Guid.TryParse(l.Account.FinancialAccountId, out var a) || a != owner))
                    return ([], [], false, []);
                if (periods.Add(record.PeriodId) && (periods.Count > 12 ||
                    (await ledger.GetPeriodAsync(record.PeriodId, ct).ConfigureAwait(false))?.LedgerBookId != book.LedgerBookId))
                    return ([], [], false, []);
                refs.Add(new(book.LedgerBookId, record.PeriodId, entry.JournalEntryId, fill, m.ActivityType,
                    record.CreatedAt, entry.Timestamp, m.EffectiveDate));
            }
            // The existing book authorization governs this acknowledgement lookup. No writer is resolved.
            var handoff = services.GetService<TradeFillAcknowledgementView>() is { } acknowledgements
                ? await acknowledgements.ReadAsync(run.FundAccountId!.Value, book.LedgerBookId, ids, ct).ConfigureAwait(false) : null;
            if (handoff is not null)
                for (var i = 0; i < page.Count; i++)
                {
                    var row = page[i];
                    var fills = row.Fills.Select(f => f with
                    {
                        CurrentHandoff = StrategyAccountingInvestigation.CurrentHandoff(admitted[i], run, f, handoff, book, postings)
                    }).ToArray();
                    page[i] = row with { Fills = fills };
                }
            if (before is null || passive is null || snapshot is null)
                return (refs, [], false, []);
            var commissions = await CurrentCommissionsAsync(ledger, scope, run, book, passive, before,
                snapshot, page, ids, postings, ct).ConfigureAwait(false);
            IReadOnlyList<StrategyStatementAllocation> allocations = [];
            if ((discover || statements.Length > 0) && commissions is { Count: > 0 }
                && TryResolveReconciliationBreakQueueScope(context, out var access)
                && access.TenantId == scope.TenantId && access.CompanyId == scope.CompanyId
                && (EndpointAuthorization.HasPermission(context, UserPermission.ViewDirectLending)
                    || EndpointAuthorization.HasPermission(context, UserPermission.ViewSecurityMaster)
                    || EndpointAuthorization.HasPermission(context, UserPermission.ManageDirectLending)
                    || EndpointAuthorization.HasPermission(context, UserPermission.ModifySecurityMaster)
                    || EndpointAuthorization.HasPermission(context, UserPermission.AdminMaintenance)))
            {
                Task<IReadOnlyList<StrategyStatementAllocation>> Read(string id, CancellationToken token) =>
                    StrategyStatementEvidence.ReadAsync(services, ledger, scope, book, id,
                        page, admitted, snapshot, commissions, postings, token);
                if (discover)
                {
                    var discovered = await StrategyStatementEvidence.ReadDiscoveredAsync(token =>
                        StrategyStatementEvidence.DiscoverAsync(services, ledger, book, commissions, token), Read, ct).ConfigureAwait(false);
                    if (discovered.Changed)
                        return (refs, commissions, true, []);
                    allocations = discovered.Rows;
                }
                else
                    allocations = await StrategyStatementEvidence.ReadSelectedAsync(statements, Read, ct).ConfigureAwait(false);
                // Reading retained statement artifacts can take longer than the receipt projection.
                // Do not attach allocations to a commission snapshot that changed in that interval.
                if (allocations.Count > 0)
                {
                    var verified = await CurrentCommissionsAsync(ledger, scope, run, book, passive, before,
                        snapshot, page, ids, postings, ct).ConfigureAwait(false);
                    if (verified is null || !commissions.SequenceEqual(verified))
                        return (refs, [], true, []);
                }
            }
            return (refs, commissions ?? [], commissions is null, allocations);
        }
        catch (Exception) when (!ct.IsCancellationRequested)
        {
            return ([], [], false, []);
        }
    }
}

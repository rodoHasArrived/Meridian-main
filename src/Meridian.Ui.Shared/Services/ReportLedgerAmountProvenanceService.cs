using Meridian.Contracts.Integrity;
using Meridian.Contracts.Workstation;
using Meridian.Ledger;
using Meridian.Reporting;
using Meridian.Storage.Ledger;
using Meridian.Ui.Shared.Evidence;

namespace Meridian.Ui.Shared.Services;

/// <summary>Resolves generated amounts exclusively from the report's retained ledger population.</summary>
public sealed partial class ReportLedgerAmountProvenanceService(
    IReportingRunStore? runs,
    PostedLedgerAmountProvenanceService postedAmounts)
{
    public static bool IsReportSubject(string subjectId) => subjectId.StartsWith("report:", StringComparison.Ordinal);

    public IReadOnlyList<ReportLedgerAmountBindingDto> List(string runId, ReportAccessQueryContext access)
    {
        var manifest = AuthorizedManifest(runId, access)
            ?? throw new KeyNotFoundException("The retained report was not found in the selected scope.");
        if (manifest.AuthoritativeSource?.LedgerPopulation is null)
            return [];
        ReportingCertifiedManifestValidation.Validate(manifest);
        var population = ReportingLedgerPopulationSnapshot.Decode(manifest.AuthoritativeSource);
        if (!MatchesManifestPopulation(manifest, population) || !ReportAmountBindingBuilder.TryReplayRetained(population, out var pack))
            throw new ReportingGovernanceException("Retained generated amount bindings do not reproduce from the certified ledger population.");
        var rows = ReportAmountBindingBuilder.DescribeStatementRows(population, pack);
        var comparisons = IndexComparatives(population);
        return population.ReportAmounts.Select(amount => amount with
        {
            SubjectId = $"report:{manifest.RunId}:{amount.AmountId}",
            SourceSnapshotHash = manifest.AuthoritativeSource.CheckpointHash,
            AmountPassport = ReportReference($"report:{manifest.RunId}:{amount.AmountId}", amount, manifest.AuthoritativeSource),
            StatementRow = rows.TryGetValue(amount.AmountId, out var row) ? row : null,
            ComparativeAmountId = Comparative(amount, population, rows, comparisons)?.AmountId
        }).ToArray();
    }

    public async Task<EvidencePacketDto?> GetPacketAsync(string subjectId, LedgerAmountScopeDto scope,
        ReportAccessQueryContext? access, CancellationToken ct = default, AmountPassportIdentityDto? passport = null,
        IReadOnlyList<AmountPassportRecordDto>? history = null)
    {
        ct.ThrowIfCancellationRequested();
        if (!TryParseSubject(subjectId, out var runId, out var amountId) || access is null)
            return null;
        var manifest = AuthorizedManifest(runId, access);
        if (manifest?.AuthoritativeSource is not { } source || source.TenantId != scope.TenantId
            || source.CompanyId != scope.CompanyId || source.FundId != scope.FundProfileId
            || source.LedgerBookId != scope.LedgerBookId.ToString("D")
            || source.AccountingPeriodId != scope.PeriodId.ToString("D"))
            return null;
        if (passport is not null && ReportIdentity(subjectId, scope, source) != passport)
            throw new AmountPassportScopeMismatchException();

        ReportingLedgerPopulationSnapshot population;
        ReportLedgerAmountBindingDto amount;
        AmountPassportChangeDto? change = null;
        try
        {
            ReportingCertifiedManifestValidation.Validate(manifest);
            population = ReportingLedgerPopulationSnapshot.Decode(source);
            if (!MatchesManifestPopulation(manifest, population) || !ReportAmountBindingBuilder.TryReplayRetained(population, out var pack))
                throw new ReportingGovernanceException("Retained amount bindings no longer reproduce from the report snapshot.");
            var amounts = population.ReportAmounts.Where(candidate => candidate.AmountId == amountId).Take(2).ToArray();
            if (amounts.Length != 1 || amounts[0].Scope != scope)
                return null;
            amount = amounts[0];

            // Only carry the requested comparison across the asynchronous evidence reads.
            if (passport is not null && population.Request.StatementControl?.Comparison is not null)
                change = RetainedChange(runId, amount, population, source,
                    ReportAmountBindingBuilder.DescribeStatementRows(population, pack));
        }
        catch (Exception exception) when (exception is ReportingGovernanceException or InvalidDataException
            or ArgumentException or LedgerValidationException or InvalidOperationException)
        {
            var invalidPacket = Packet(subjectId, scope, "Generated report amount", 0m,
                manifest.ResolvedParameters?.PresentationCurrency ?? "", [], [],
                ["Generated amount proof is blocked: the retained ledger population or amount binding is missing, altered, or invalid."]);
            if (passport is null)
                return invalidPacket;
            return WithPassport(invalidPacket, new(passport, null, AmountPassportFacts.CurrencyUnit, "calculated", false),
                source, null, [], history ?? [], false, false);
        }
        var evidence = new Dictionary<string, LedgerAmountProofEvidenceDto>(StringComparer.Ordinal);
        var nodes = new Dictionary<string, EvidenceNodeDto>(StringComparer.Ordinal);
        var edges = new List<EvidenceEdgeDto>();
        var warnings = new List<string>();
        var accountingAttestations = new List<AccountingPreparerAttestationDisclosureDto>();
        var passportSources = new List<AmountPassportRecordDto>();
        var staleSupport = false;
        var contributingJournals = IndexContributingJournals(population.Journals, amount.LedgerEntryIds);
        var journalEntryIds = amount.JournalEntryIds.ToHashSet();
        foreach (var entryId in amount.LedgerEntryIds)
        {
            if (!contributingJournals.TryGetValue(entryId, out var match) || match.Count != 1
                || !journalEntryIds.Contains(match.Record.Entry.JournalEntryId))
            {
                warnings.Add("A contributing journal or line is missing or ambiguous in the retained report population.");
                continue;
            }
            var record = match.Record;
            var line = record.Entry.Lines.Single(item => item.EntryId == entryId);
            var postedSubject = $"{record.Entry.JournalEntryId:D}:{line.EntryId:D}:{(line.Debit > 0m ? "debit" : "credit")}";
            // Historical balances may legitimately include earlier periods in the same book.
            // Their source association must retain the journal's own period, never the report period.
            var lineScope = scope with { PeriodId = record.PeriodId };
            if (passport is not null)
                passportSources.Add(new("journal-line", postedSubject, $"Contributing {line.Account.Name} posting",
                    Passport: AmountPassportFacts.PostedReference(record, line, lineScope, amount.Currency).Identity));
            // Classify the exact frozen record before source readiness can withhold its routes.
            // A report-level approval cannot cure an upstream preparer-only accounting decision.
            accountingAttestations.AddRange(AccountingPreparerAttestationDisclosure.Read(record, lineScope) ?? []);
            var proof = await postedAmounts.GetRetainedPacketAsync(postedSubject, lineScope, record, amount.Currency, ct)
                .ConfigureAwait(false);
            var verified = proof?.LedgerAmount;
            staleSupport |= verified?.RetainedSupportStale == true;
            if (verified is null || verified.Status != EvidenceStatusDto.Ready
                || !string.Equals(verified.Currency, amount.Currency, StringComparison.OrdinalIgnoreCase)
                || line.Currency is { } currency
                    && !string.Equals(currency.FunctionalCurrency, amount.Currency, StringComparison.OrdinalIgnoreCase))
            {
                warnings.Add("Verified retained source evidence is unavailable for a contributing journal line. Generated amount proof is blocked.");
                warnings.AddRange(proof?.Warnings ?? []);
                continue;
            }
            // One retained document may support several contributing lines, and each line's
            // intake is its own vault artifact with its own digest. Report-level identities are
            // therefore qualified by the posting they verify, so the packet keeps every verified
            // artifact rather than collapsing or rejecting a reused source identity.
            var ledgerRecordId = $"journal-line:{postedSubject}";
            string Qualify(string id) => id == ledgerRecordId ? id : $"{id}@{postedSubject}";
            foreach (var item in verified.Evidence)
            {
                var retained = item with
                {
                    EvidenceId = Qualify(item.EvidenceId),
                    SourceScope = lineScope,
                    SourceSubjectId = postedSubject,
                    Route = RebindSourceRoute(item.Route, subjectId, scope, item.ContentHash)
                };
                if (!evidence.TryAdd(retained.EvidenceId, retained))
                    warnings.Add("Contributing lines retain ambiguous supporting-evidence identities. Generated amount proof is blocked.");
            }
            foreach (var node in proof!.Nodes)
                nodes.TryAdd(Qualify(node.EvidenceId), node with
                {
                    EvidenceId = Qualify(node.EvidenceId),
                    ArtifactRefs = node.ArtifactRefs.Select(artifact => artifact with
                    {
                        ArtifactId = Qualify(artifact.ArtifactId),
                        Route = RebindSourceRoute(artifact.Route, subjectId, scope, artifact.Hash)
                    }).ToArray()
                });
            edges.AddRange(proof.Edges.Select(edge => edge with { FromId = Qualify(edge.FromId), ToId = Qualify(edge.ToId) }));
        }
        if (amount.LedgerEntryIds.Count == 0)
            warnings.Add("The generated amount has no retained contributing ledger lines.");
        // Any incomplete contributor blocks the complete report amount. Do not expose routes from
        // an otherwise valid subset as if that subset proved the retained total.
        var attestations = AccountingPreparerAttestationDisclosure.Union(accountingAttestations);
        var packet = warnings.Count != 0
            ? Packet(subjectId, scope, amount.Label, amount.Amount, amount.Currency, [], [], warnings.Distinct().ToArray(),
                accountingAttestations: attestations)
            : Packet(subjectId, scope, amount.Label, amount.Amount, amount.Currency,
                evidence.Values.ToArray(), nodes.Values.ToArray(), [], edges, attestations);
        if (passport is null)
            return packet;
        var withPassport = WithPassport(packet, ReportReference(subjectId, amount, source),
            source, amount.Amount, passportSources, history ?? [],
            amount.LedgerEntryIds.Count > 0 && passportSources.Count == amount.LedgerEntryIds.Count, staleSupport);
        return WithRetainedChange(withPassport, change);
    }

    /// <summary>
    /// For each requested line id, the first retained journal holding that line and how many
    /// journals hold it, read in one pass over the population. A count other than one is missing
    /// or ambiguous support, exactly as a per-line scan of every journal would find it.
    /// </summary>
    internal static Dictionary<Guid, (LedgerJournalEntryRecord Record, int Count)> IndexContributingJournals(
        IReadOnlyList<LedgerJournalEntryRecord> journals, IReadOnlyList<Guid> entryIds)
    {
        var index = new Dictionary<Guid, (LedgerJournalEntryRecord Record, int Count)>(entryIds.Count);
        if (entryIds.Count == 0)
            return index;
        var requested = entryIds.ToHashSet();
        var seenInRecord = new HashSet<Guid>();
        foreach (var record in journals)
        {
            seenInRecord.Clear();
            foreach (var line in record.Entry.Lines)
            {
                // A record counts once per line id, however many of its lines carry that id.
                if (!requested.Contains(line.EntryId) || !seenInRecord.Add(line.EntryId))
                    continue;
                index[line.EntryId] = index.TryGetValue(line.EntryId, out var existing)
                    ? (existing.Record, existing.Count + 1)
                    : (record, 1);
            }
        }
        return index;
    }

    private ReportingOutputManifest? AuthorizedManifest(string runId, ReportAccessQueryContext access)
    {
        if (runs is null || !access.RequireBoundScope || string.IsNullOrWhiteSpace(access.ActorPrincipalId)
            || string.IsNullOrWhiteSpace(access.TenantId) || string.IsNullOrWhiteSpace(access.CompanyId))
            return null;
        var manifest = runs.GetManifest(access.TenantId, runId);
        return manifest is not null && manifest.Status != ReportingRunStatus.Failed
            && ReportAccessPolicyEvaluator.Evaluate(manifest, access).IsAccessible ? manifest : null;
    }

    private static bool MatchesManifestPopulation(ReportingOutputManifest manifest, ReportingLedgerPopulationSnapshot population)
        => Sha256Digest.FixedEquals(ReportingCertifiedManifestValidation.ComputeCertifiedRowsHash(manifest.CertifiedDatasetRows),
            ReportingCertifiedManifestValidation.ComputeCertifiedRowsHash(population.DatasetRows));

    private static string? RebindSourceRoute(string? route, string subjectId, LedgerAmountScopeDto scope, string? hash)
    {
        if (route is null)
            return null;
        var query = route.IndexOf('?');
        return (query < 0 ? route : route[..query])
            + $"?ledgerAmountSubjectId={Uri.EscapeDataString(subjectId)}&ledgerBookId={scope.LedgerBookId:D}"
            + $"&periodId={scope.PeriodId:D}&fundProfileId={Uri.EscapeDataString(scope.FundProfileId)}&expectedContentHash={hash}";
    }

    internal static bool TryParseSubject(string subjectId, out string runId, out string amountId)
    {
        runId = amountId = "";
        if (!IsReportSubject(subjectId))
            return false;
        var split = subjectId.LastIndexOf(':');
        if (split <= "report:".Length || !Sha256Digest.IsCanonical(subjectId[(split + 1)..]))
            return false;
        runId = subjectId["report:".Length..split];
        amountId = subjectId[(split + 1)..];
        return true;
    }

    internal static EvidencePacketDto Packet(string subjectId, LedgerAmountScopeDto scope, string label,
        decimal amount, string currency, IReadOnlyList<LedgerAmountProofEvidenceDto> evidence,
        IReadOnlyList<EvidenceNodeDto> nodes, IReadOnlyList<string> warnings,
        IReadOnlyList<EvidenceEdgeDto>? sourceEdges = null,
        IReadOnlyList<AccountingPreparerAttestationDisclosureDto>? accountingAttestations = null)
    {
        var status = warnings.Count == 0 ? EvidenceStatusDto.Ready : EvidenceStatusDto.Blocked;
        var subject = new EvidenceSubjectDto(subjectId, EvidenceSubjectResolver.LedgerAmountKind,
            label, TrialBalanceAmountProvenanceService.IsSubject(subjectId) ? "Accounting" : "Reporting", null,
            TrialBalanceAmountProvenanceService.IsSubject(subjectId) ? "AccountingTrialBalance" : "ReportRunGovernance", scope.LedgerBookId);
        var ids = evidence.Select(item => item.EvidenceId).ToArray();
        string[] missing = status == EvidenceStatusDto.Ready ? [] : ["retained-report-amount-support"];
        var completeness = new EvidenceCompletenessDto(status == EvidenceStatusDto.Ready ? 100 : 0, status,
            ids.Concat(missing).ToArray(), ids, missing, [], [])
        {
            BlockingIssueCount = warnings.Count,
            ValidationIssues = warnings.Select(warning => new EvidenceValidationIssueDto("report-amount-proof",
                EvidenceValidationSeverityDto.Critical, warning)).ToArray()
        };
        var ledgerIds = evidence.Where(item => item.Kind == "ledger-record").Select(item => item.EvidenceId).ToArray();
        var sourceIds = evidence.Where(item => item.Kind != "ledger-record").Select(item => item.EvidenceId).ToArray();
        return new EvidencePacketDto(subject, DateTimeOffset.UtcNow, nodes, sourceEdges ?? [], completeness, [], warnings)
        {
            LedgerAmount = new LedgerAmountProofDto(subjectId, scope, amount, currency, status, evidence, warnings)
            {
                AccountingPreparerAttestations = accountingAttestations,
                OrdinaryRecordedApprovalSatisfied = accountingAttestations is { Count: > 0 } ? false : null
            },
            ProofChain = new EvidenceProofChainDto(completeness.Score, status, status == EvidenceStatusDto.Ready ? 2 : 0, 2,
                [new(EvidenceProofChainLayerKindDto.Source, "Verified retained sources", status,
                    completeness.Score, sourceIds, sourceIds, sourceIds, [], missing, ["source-document"],
                    "Every contributing line requires exact retained accounting scope and verified source bytes."),
                 new(EvidenceProofChainLayerKindDto.Ledger, "Retained aggregate journal lines", status,
                    completeness.Score, ledgerIds, ledgerIds, ledgerIds, [], missing, ["ledger-record"],
                    "The amount reproduces from its exact retained journal population.")],
                status == EvidenceStatusDto.Ready ? "Verified retained evidence supports this generated amount." : "Generated amount proof is blocked.")
        };
    }
}

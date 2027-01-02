// Synthetic HTTP boundary. The shell uses accounting.normal and the research reads below
// deliberately have no dependency on a provider, broker or local operator files.
export const revision = "a".repeat(64);
export const older = "b".repeat(64);
const now = "2026-09-14T13:00:00.000Z";
const prior = "2026-07-01T13:00:00.000Z";
const definition = {
  name: "Spread rotation", description: "Rotate the hedge when the closing spread crosses its entry level.",
  version: "2", instruments: ["AAA", "BBB"].map((symbol, index) => ({ alias: index ? "B" : "A", symbol, constants: {} })),
  parameters: { threshold: 2 }, series: [{ name: "spread", expression: "A.close - B.close" }],
  baseAllocations: [{ instrument: "A", weight: 0.5 }], rebalances: [], halts: [],
  rules: [{ name: "Rotate hedge", entry: "spread > threshold", filters: [], notional: "capacity",
    legs: [{ instrument: "B", side: "Buy", weight: 1 }], exits: [{ reason: "Mean reversion", when: "spread < 0" }],
    entryOrderWorkingDays: 3, cooldownDays: 0, balanceLegs: false,
    entryOrder: { type: "Market", limitOffsetBps: 0 }, exitOrder: { type: "Market", limitOffsetBps: 0 } }],
  data: { maxStaleDays: 3, resetWindowsOnGap: true, requireFreshPrices: false }, maxOpenTrades: 1, allowShort: false
};
const saved = { definitionId: "rotation", revision, definition, updatedAt: now, updatedBy: "Research desk" };
const assumptions = { from: "2025-01-02", to: "2025-12-31", initialCash: 100000, commissionMinimum: 1,
  slippageBasisPoints: 5, commissionPerShare: 0.005, maxParticipationRate: 0.1, corporateActions: "SecurityMaster" };
const backtest = { summary: { netPnl: 0, totalReturn: 0, maxDrawdownPercent: 0.06, sharpeRatio: null,
  initialCapital: 100000, finalEquity: 100000, annualizedReturn: 0, totalTrades: 12, fillCount: 24,
  tradingDays: 250, totalCommissions: 24, winRate: 0.5, cashEventIncome: 0 },
  dataQualityWarnings: [], outcomeFingerprint: "synthetic-result" };
const interactive = {
  validation: { isRunnable: true, diagnostics: [] },
  summary: { ...backtest.summary, finalEquity: 101220, netPnl: 1220, totalReturn: 0.0122, tradingDays: 15,
    maxDrawdownPercent: 0.006, totalTrades: 1, fillCount: 2, totalCommissions: 2 },
  equity: [100000, 100180, 99760, 100020, 100380, 100520, 100280, 100340, 100840, 100240, 100430, 100960, 101010, 100780, 101220]
    .map((equity, index) => ({ date: "2024-08-" + String([2,5,6,7,8,9,12,13,14,15,16,19,20,21,22][index]).padStart(2, "0"), equity })),
  dataReceivedThroughUtc: "2025-02-25T13:00:00.000Z",
  fills: [{ date: "2024-08-05", symbol: "BBB", quantity: 100, price: 31.50, commission: 1 },
    { date: "2024-08-22", symbol: "BBB", quantity: -100, price: 43.72, commission: 1 }],
  journal: [{ date: "2024-08-05", series: { spread: 3 }, events: [{ rule: "Rotate hedge", action: "Enter", reason: null, notional: 3150 }] }],
  seriesNames: ["spread"], warnings: []
};
const records = [revision, older].map((hash, index) => ({
  evidenceId: index ? "previous-result" : "latest-result", definitionId: "rotation", definitionRevision: hash,
  kind: "Backtest", recordedAt: index ? prior : now, recordedBy: "Research desk", assumptions,
  warnings: [], backtest, economicFingerprint: "synthetic", definition: index
    ? { ...definition, version: "1", description: "Original hedge rule", parameters: { threshold: 1 } } : definition
}));
const biasWarnings = [{ code: "survivorship", severity: "Warning", title: "Survivorship bias", detail: "Check historical universe membership." }];
records[1].backtest = { ...backtest, biasWarnings };
records[1].assumptions = { ...assumptions, maxParticipationRate: 0, dataReceivedThroughUtc: "2035-01-01T00:00:00.000Z" };
records.push({ ...records[1], kind: "CostSensitivity", evidenceId: "historical-cost", recordedAt: "2026-06-12T15:00:00.000Z",
  backtest: null, costSensitivity: { breakevenSlippageBasisPoints: 5,
    levels: [{ slippageBasisPoints: 1, ruleContribution: 55, netPnl: 40 }, { slippageBasisPoints: 5, ruleContribution: 0, netPnl: 0 }] } });
const research = {
  definitionId: "rotation", currentRevision: revision, unreadableRecords: 0,
  thesisHistory: [revision, older].map((hash, index) => ({ definitionRevision: hash, sequence: 2 - index,
    recordedAt: index ? prior : now, recordedBy: "Research desk", thesis: { rationale: index ? "Initial spread hypothesis" : "Spread compression",
      expectedEdge: "Temporary divergence between paired assets", falsificationCriterion: "No excess return after costs" } })),
  evidence: records.map((record, index) => ({ record: { ...record, definition: undefined }, applicability: index ? "Superseded" : "Current" })),
  review: { outcome: "FindingsToReview", assessedAt: now, authority: "Evidence grants no trading authority.",
    maxEvidenceAgeDays: 90, supersededEvidence: 1, supersededRevision: older,
    changesSinceSupersededRevision: [{ area: "Parameters", detail: "Threshold changed from 1 to 2.", economic: true }],
    requirements: [{ id: "cost", title: "Cost sensitivity", mandatory: true, status: "Missing", detail: "Review the effect of higher transaction costs.", evidenceIds: [] }] }
};
research.thesisHistory.unshift({ ...research.thesisHistory[1], sequence: 0, thesis: { rationale: "Superseded hypothesis" } });
const project = { projectId: "11111111111111111111111111111111", name: "Hedge calibration", hypothesis: "Lower turnover should preserve the edge.",
  definitionIds: ["rotation"], tags: ["market-neutral", "pairs"], revision: 2, baselineExperimentId: "22222222222222222222222222222222",
  createdAt: prior, updatedAt: now, archived: false, description: "Synthetic comparison" };
export const workingSetId = "ws-" + "d".repeat(32);
const workingSet = { workingSetId, name: "Sealed daily bars", isActive: true, purpose: "Spread calibration",
  symbols: ["AAA", "BBB", "CCC"], from: "2024-01-02", to: "2025-12-31", eventTypes: ["HistoricalBar"],
  datasetIdentity: "partition-set", partitionCount: 300, totalBytes: 12000, coveredWeekdays: 300, expectedWeekdays: 300,
  sources: ["Synthetic"], usageRights: "NotEstablished", sealedBy: "Research desk", sealedAtUtc: prior, retiredAtUtc: null };
const dataset = { status: "VerifiedImmutable", workingSetId, datasetIdentity: "partition-set",
  findings: [], verifiedAt: prior, replayPermitted: true };
const experiment = { experimentId: "22222222222222222222222222222222", projectId: project.projectId, projectRevision: 1, definitionId: "rotation",
  definitionRevision: older, parameters: { threshold: 1 }, universe: ["AAA", "BBB"], assumptions: { ...assumptions, benchmarkSymbol: "CCC", workingSetId },
  dataset, currency: "USD", createdAt: prior, status: "Configured", strategyArtifactId: "research-only" };
const attempt = { experimentId: "22222222222222222222222222222222", projectId: project.projectId, attemptId: "44444444444444444444444444444444", kind: "Backtest",
  status: "Completed", submittedAt: now, resultId: "result-01", reproduction: "NotAttempted" };
const runs = ["Paper", "Backtest", "Backtest"].map((mode, index) => ({
  runId: "run-" + index, strategyId: "mean", strategyName: "Mean reversion", mode, engine: "MeridianNative",
  status: index ? "Completed" : "Paused", startedAt: prior, lastUpdatedAt: now, fillCount: 0,
  datasetReference: "Daily closes", strategyVersionSha256: index === 2 ? null : "c".repeat(64), totalReturn: null, netPnl: null
}));
const designer = { name: "Trend filter", documentId: "trend", validationSummary: "Valid", version: "1",
  description: "A guarded trend signal", revision: "design-9", datasetReference: "daily", universe: ["DDD"],
  transitions: [], cells: [{ cellId: "ema", label: "Trend", kind: "visual", source: "PRICE > 100", purpose: "filter", fieldRefs: ["PRICE"] }],
  metadata: {}, createdAt: prior, updatedAt: prior };
const registry = [{ name: "SMA crossover", strategyId: "sma", version: "1.0", type: "Momentum",
  description: "Reference crossover strategy", assetUniverse: ["EEE"], parameterSchema: [],
  requiredDataInputs: [{ assetClass: "Equity", kind: "PriceBars", description: "Daily close", missingDataPolicy: "Block" }],
  supportedModes: ["Backtest", "PaperValidation"], source: "Synthetic code strategy" }];
const draftRevision = { revision: 1, name: "Paper review plan", plannedCapital: 100000, currency: "USD", lossTolerance: null,
  fundAccountId: null, feedReference: "Daily closes", evaluationSchedule: "After close", parameterOverrides: {}, notes: null,
  reason: null, sourceStrategyArtifactId: null, sourceInputHashSha256: null, sourceParameterDigest: "synthetic", revisedBy: "Research desk", revisedAt: prior };
const deployment = { draftId: "plan-1", status: "open", readiness: "gate-blocked", readinessDetail: "Awaiting paper evidence",
  sourceRunId: "run-0", sourceRunMode: "paper", targetMode: "live", strategyId: "mean", strategyName: "Mean reversion",
  current: draftRevision, revisions: [draftRevision], findings: [], parameters: [], approval: null, evidenceReference: null,
  capital: { plannedCapital: 100000, sourceCapital: 100000, capitalRatio: 1, sourceMaxDrawdownFraction: null, drawdownAtPlannedCapital: null,
    lossTolerance: null, otherOpenDrafts: 0, otherOpenDraftsCapital: 0 },
  gate: { read: true, eligible: false, reason: "Paper run paused", blockingReasons: ["Paper run paused"] },
  createdBy: "Research desk", createdAt: prior, unreadableRecords: 0, authority: "A draft grants no execution authority." };
const list = items => ({ items, offset: 0, nextOffset: null });

export async function installWorkspace(page) {
  const writes = [];
  // Keep native editor autosave and Quant Lab parameter discovery on this page.
  // The synthetic host refuses remote draft sync. Builder retains its local copy.
  await page.route("**/api/workstation/operator/workspace?since=*", route => route.fulfill({
    json: { installationId: "synthetic", since: 0, watermark: 0, items: [] }
  }));
  await page.route("**/api/workstation/operator/workspace/items/draft-*", route => route.fulfill({
    status: 503, json: { error: "Draft sync unavailable in this scenario" }
  }));
  await page.route("**/api/quant/parameters", route => route.fulfill({ json: { parameters: [] } }));
  await page.route("**/api/auth/me", route => route.fulfill({ json: {
    username: "scenario-operator", permissionNames: ["ViewStrategies", "ManageStrategies"]
  } }));
  await page.route("**/api/storage/working-sets", route => route.fulfill({ json: { complete: true, problems: [], workingSets: [workingSet] } }));
  const base = "/api/workstation/strategy/builder/";
  await page.route("**/api/workstation/host-identity", route => route.fulfill({ json: {
    installationId: "synthetic", environmentClassification: "demonstration", environmentDeclared: true, installationCreatedAt: prior,
    applicationVersion: "1.0", workspaceSyncProtocolVersion: 1, observedAt: now
  } }));
  await page.route("**/api/workstation/operator/investigations", route => route.fulfill({ json: [{
    investigationId: "investigation-01", question: "What changed in the hedge?", notes: "Personal context", revision: 1, createdAt: prior, updatedAt: now,
    pages: [{ route: "/strategy/library?source=builder&strategyId=rotation&revision=" + older + "&workspace=history&evidenceId=historical-cost",
      label: "Prior cost study", addedAt: prior }]
  }] }));
  await page.route("**/api/workstation/operator/investigations/investigation-01/freshness", route =>
    route.fulfill({ json: { investigationId: "investigation-01", revision: 1, checkedAt: now, pages: [] } }));
  await page.route("**/api/workstation/runs/run-0/deployment-drafts", route => route.fulfill({ json: {
    runId: "run-0", runMode: "paper", approvedUnder: null, draftsFromThisRun: [{ draftId: deployment.draftId }], notes: []
  } }));
  await page.route("**/api/workstation/deployment-drafts/plan-1", route => route.fulfill({ json: deployment }));
  await page.route("**/api/workstation/runs/run-0/monitoring", route => route.fulfill({ json: {
    runId: "run-0", runMode: "paper", strategyId: "mean", strategyName: "Mean reversion", asOf: now,
    summary: "Paper engine paused", activity: { status: "paused", detail: "Paused for review" },
    findings: [], measures: [], observations: [], observationCount: 0, unreadableRecords: 0,
    tolerance: { lossTolerance: null }, method: "Session observations", authorityStatement: "Monitoring is read only."
  } }));
  await page.route("**/api/workstation/runs/run-0/accounting-evidence**", route => route.fulfill({ json: {
    runId: "run-0", strategyId: "mean", runMode: "paper", accountId: "synthetic", asOf: now, coverage: [], orders: [],
    statementAllocations: [], currentCommissions: [], currentRunJournals: [], nextCursor: null
  } }));
  await page.route("**/api/workstation/runs/compare", route => route.fulfill({ json: runs.slice(0, 2).map(run => ({
    ...run, finalEquity: null, maxDrawdown: null, sharpeRatio: null, promotionState: "None", hasLedger: false, hasAuditTrail: false
  })) }));
  await page.route("**/api/workstation/runs/*/equity-curve", route => {
    const runId = new URL(route.request().url()).pathname.split("/").at(-2);
    return route.fulfill({ json: { runId, points: [0, 1, 2].map(day => ({
      date: "2025-01-0" + (day + 6), totalEquity: 100000 + day * (runId === "run-0" ? 50 : 75)
    })) } });
  });
  await page.route("**/api/workstation/runs/history**", route => route.fulfill({ json: runs }));
  await page.route("**/api/workstation/strategy/engine/definitions", route => route.fulfill({ json: registry }));
  await page.route("**/api/workstation/strategy/designer/drafts**", route => route.fulfill({
    json: route.request().url().endsWith("drafts") ? [designer] : designer
  }));
  const store = new Map([[saved.definitionId, saved]]);
  const projects = [project];
  const experiments = [experiment];
  const attempts = [attempt];
  const output = [];
  await page.route("**/api/workstation/strategy/builder/**", async route => {
    const request = route.request();
    const path = new URL(request.url()).pathname.slice(base.length);
    const json = value => route.fulfill({ json: value });
    if (request.method() !== "GET") {
      const body = request.postDataJSON();
      writes.push({ path, body });
      if (path === "definitions") {
        const stored = store.get(body.definitionId);
        if (stored?.revision !== body.expectedRevision) return route.fulfill({ status: 409, json: { error: "Revision moved" } });
        const copy = { ...saved, ...body, revision: "e".repeat(64) };
        store.set(body.definitionId, copy);
        return json({ saved: copy, validation: { isRunnable: true, diagnostics: [] } });
      }
      if (path === "research-projects") {
        const item = { ...project, ...body, projectId: "6".repeat(32), revision: 1, baselineExperimentId: null };
        projects.push(item);
        return route.fulfill({ status: 201, json: item });
      }
      if (path === "definitions/rotation/research/trials/backtest") return json(interactive);
      if (path === "validate") return json({ isRunnable: true, diagnostics: [] });
      if (path.endsWith("/experiments")) {
        const projectId = path.split("/")[1];
        const item = { ...experiment, ...body, projectId, parameters: { ...definition.parameters, ...body.parameterOverrides },
          projectRevision: body.expectedProjectRevision, experimentId: (projectId === project.projectId ? "3" : "7").repeat(32), dataset: body.assumptions.workingSetId ? dataset :
          { ...dataset, status: "Mutable", workingSetId: null, verifiedAt: null, datasetIdentity: null } };
        experiments.unshift(item);
        return route.fulfill({ status: 201, json: item });
      }
      if (path.endsWith("/attempts")) {
        const prior = attempts.find(item => item.submissionId === body.submissionId);
        if (prior) return route.fulfill({ status: 202, json: prior });
        const [, projectId, , experimentId] = path.split("/");
        const item = { ...attempt, projectId, experimentId, attemptId: "5".repeat(32), ...body };
        if (body.kind === "RecordBacktest") {
          const config = experiments.find(row => row.experimentId === experimentId);
          const saved = store.get(config.definitionId);
          item.evidenceId = "recorded-" + (output.length + 1);
          item.resultId = "result-02";
          item.attemptId = "8".repeat(32);
          output.push({ ...records[0], definitionId: config.definitionId, definitionRevision: config.definitionRevision,
            definition: saved.definition, assumptions: config.assumptions, evidenceId: item.evidenceId });
          attempts.push(item);
          // The job may already be queued when the index write fails. A replay
          // of the original submission must return its receipt without a second record.
          return route.fulfill({ status: 503, json: { error: "Research storage is unavailable.", code: "StorageUnavailable" } });
        }
        attempts.push(item);
        return route.fulfill({ status: 202, json: item });
      }
      if (path === "research-projects/11111111111111111111111111111111") return route.fulfill({ status: 409, json: {
        error: "Project changed. Read the current revision.", code: "RevisionConflict", currentRevision: 3
      } });
      return route.fulfill({ status: 403, json: { error: "Access denied" } });
    }
    if (path === "definitions") return json([{ ...saved, name: definition.name, description: definition.description, symbols: ["AAA", "BBB"], ruleCount: 1 }]);
    const [category, id, part] = path.split("/");
    if (category === "definitions" && store.has(id)) {
      if (!part) return json(store.get(id));
      if (path === "definitions/" + id + "/research") return json(id === "rotation" ?
        { ...research, currentRevision: store.get(id).revision } :
        { ...research, currentRevision: store.get(id).revision, definitionId: id, thesisHistory: [],
          evidence: output.filter(record => record.definitionId === id).map(record => ({ record: { ...record, definition: undefined }, applicability: "Current" })) });
    }
    if (path === "definitions/retired/research") return json({ ...research, definitionId: "retired", currentRevision: null,
      evidence: research.evidence.map(entry => ({ ...entry, record: { ...entry.record, definitionId: "retired" } })) });
    if (path === "definitions/retired/research/evidence/latest-result") return json({ ...records[0], definitionId: "retired" });
    if (path.endsWith("/strategy-run")) return json({ status: "Ready", evidenceId: path.split("/").at(-2) });
    if (path.includes("/research/evidence/")) return json([...records, ...output].find(record => path.endsWith("/" + record.evidenceId)));
    if (path === "research-projects") return json(list(projects));
    if (path === "research-projects/11111111111111111111111111111111") return json(request.url().endsWith("revision=1")
      ? { ...project, revision: 1, hypothesis: "Frozen experiment hypothesis" } : project);
    if (path === "research-projects/" + "6".repeat(32)) return json(projects.find(item => item.projectId === id));
    if (path.endsWith("/experiments")) return json(list(experiments.filter(item => item.projectId === id)));
    if (path.includes("/experiments/")) {
      const experimentId = path.split("/")[3];
      const row = attempts.find(item => item.experimentId === experimentId);
      if (path.endsWith("/attempts")) return json(list(row ? [row] : []));
      if (path.endsWith("/lineage")) return json({ ...experiments.find(e => e.experimentId === experimentId),
        attemptId: row?.attemptId ?? null, resultId: row?.resultId ?? null, originalDataset: dataset, currentDataset: dataset,
        reproduction: "NotAttempted", limitations: [] });
      if (path.endsWith("/result")) return json({ ...row, dataset, backtest: { ...backtest, biasWarnings }, warnings: [], dataReceivedThroughUtc: prior,
        engineVersion: "fixture", instrumentCoverage: [{ instrument: "AAA", status: "Complete", calendar: "Exchange", observedSessions: 250,
          expectedSessions: 250, missingSessions: [] }], dataSources: [{ symbol: "AAA", source: "Fixture", bars: 250 }] });
      return json(row);
    }
    if (path === "study-runs") return json({ runs: [], unreadable: 0, acceptingRuns: true });
    if (path.endsWith("/research/sweeps")) return json({ definitionId: "rotation", experiments: [], unreadable: 0 });
    if (path.endsWith("/research/trials")) return json({ definitionId: "rotation", readable: true, distinctTrials: 2, notes: [], unremembered: 0 });
    if (path === "catalog") return json({ functions: [], fields: [], operators: [], variables: [] });
    if (path === "definitions/denied") return route.fulfill({ status: 403, json: { error: "Forbidden" } });
    if (path.startsWith("definitions/") && !path.startsWith("definitions/rotation/")) return route.fulfill({ status: 404, json: { error: "Missing" } });
    return json([]);
  });
  return writes;
}

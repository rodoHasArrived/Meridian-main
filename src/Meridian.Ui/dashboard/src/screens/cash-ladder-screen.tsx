import { CashLadderLiquidity } from "./cash-ladder-screen.liquidity";
import { StatusBanner } from "@/components/ui/status-banner";
import { CashInTransitPanel } from "@/screens/cash-ladder-screen.cash-in-transit";
import { CashLadderPeriodComparison } from "@/screens/cash-ladder-screen.comparison";
import { CashForecastGuide } from "@/components/meridian/cash-forecast-guide";
import { AccountBondPlanningPanel } from "@/components/meridian/account-bond-planning-panel";
import { BankBalanceReviewPanel } from "@/components/meridian/bank-balance-review-panel";
import { useEffect, useRef, useState } from "react";
import { Link } from "react-router-dom";
import { ArrowLeft, Layers3 } from "lucide-react";
import { ChartEvidenceMark, ChartEvidenceView, type ChartEvidence } from "@/components/charts/chart-evidence";
import { Button } from "@/components/ui/button";
import { Input } from "@/components/ui/input";
import { Select } from "@/components/ui/select";
import { TechnicalDetails } from "@/components/ui/technical-details";
import { Card, CardContent, CardDescription, CardHeader, CardTitle } from "@/components/ui/card";
import { MetricTile, EmptyState } from "@/components/data/concrete";
import { DenseDataTable, type DenseDataTableColumn } from "@/components/meridian/ui-kit-primitives";
import { getPortfolioCashLadder } from "@/lib/api/portfolio-cash-ladder.api";
import { WORKSTATION_ROUTE_CATALOG, workstationRouteWithQuery } from "@/lib/workspace";
import { CashLadderProjectionEvidence } from "@/screens/cash-ladder-screen.projection-evidence";
import { cn } from "@/lib/utils";
import {
  buildCashLadderChart,
  formatCashLadderDate,
  formatCashLadderThreshold,
  selectActiveScenario,
  selectBucketContributions,
  selectScenarioOptions,
  selectSummaryCards,
  CASH_LADDER_CHART_HEIGHT,
  CASH_LADDER_CHART_PADDING,
  CASH_LADDER_CHART_WIDTH,
  CASH_LADDER_SOURCE_ORDER,
  sourcePaletteIndex,
  type CashLadderDrillRow
} from "@/screens/cash-ladder-screen.view-model";
import type { PortfolioCashLadder } from "@/types/portfolio-cash-ladder.types";

import { VALUE_STATE_LABELS } from "@/lib/format";
const SOURCE_PALETTE = [
  "var(--chart-series-1, #29323A)",
  "var(--chart-series-2, #5D7286)",
  "var(--chart-series-3, #2E4B6E)",
  "var(--chart-series-4, #7890A4)",
  "var(--chart-series-5, #8C918F)",
  "var(--chart-series-6, #4B5C6B)",
  "var(--chart-series-7, #606870)"
] as const;

const GRID = "var(--chart-grid, #E2DED5)";
const AXIS = "var(--chart-axis, #606870)";
const BORDER = "var(--chart-border, #AAA49A)";
const CUMULATIVE = "var(--chart-equity, #2E7655)";
const THRESHOLD = "var(--chart-warning, #986717)";

const metricToneMap = {
  default: "neutral",
  success: "success",
  warning: "warning",
  danger: "danger"
} as const;

function drillColumns(onInspect: (row: CashLadderDrillRow) => void): DenseDataTableColumn<CashLadderDrillRow>[] {
  return [
  {
    id: "instrument",
    label: "Instrument",
    render: (row) => (
      <div className="flex flex-col">
        {row.assetClass !== "CapitalActivity" && row.securityId && row.securityId !== "00000000-0000-0000-0000-000000000000" ? (
          <Link className="font-semibold text-foreground underline underline-offset-2" to={workstationRouteWithQuery("portfolioAssetDetail", { securityId: row.securityId })}>{row.instrument}</Link>
        ) : <span className="font-semibold text-foreground">{row.instrument}</span>}
        <span className="text-xs text-muted-foreground">{row.assetClass}</span>
      </div>
    )
  },
  {
    id: "flow",
    label: "Flow",
    render: (row) => (
      <div className="flex flex-col">
        <span className="text-foreground">{row.flowType}</span>
        <span className="text-xs text-muted-foreground">{row.sourceLane}</span>
      </div>
    )
  },
  {
    id: "due-date",
    label: "Due",
    render: (row) => <span className="font-mono text-foreground">{row.dueDate}</span>
  },
  {
    id: "amount",
    label: "Amount",
    align: "right",
    render: (row) => (
      <span className={cn("font-mono", row.amountTone === "success" ? "text-success" : "text-danger")}>
        {row.amountLabel}
      </span>
    )
  },
  {
    id: "currency",
    label: "Ccy",
    render: (row) => <span className="font-mono text-muted-foreground">{row.currency}</span>
  },
  {
    id: "projection-run",
    label: "Projection run",
    render: (row) => (
      <div className="flex flex-col">
        {row.assetClass !== "CapitalActivity" && row.projectionRunIdentity && row.securityId && row.securityId !== "00000000-0000-0000-0000-000000000000" ? (
          <button type="button" className="text-left font-mono text-foreground underline underline-offset-2" aria-label={`Inspect projection run for ${row.instrument}`} onClick={() => onInspect(row)}>{row.projectionRunId}</button>
        ) : <span className="font-mono text-foreground">{row.projectionRunId}</span>}
        <span className="text-xs text-muted-foreground">{row.projectionEngineVersion}</span>
      </div>
    )
  },
  {
    id: "terms-version",
    label: "Terms version",
    render: (row) => <span className="font-mono text-xs text-muted-foreground">{row.termsVersion}</span>
  },
  {
    id: "source",
    label: "Source",
    render: (row) => <div className="flex flex-col gap-1 text-xs text-muted-foreground">
      {row.sourceDomain === "SecurityMaster" && row.sourceEntityId ? (
        <Link className="underline underline-offset-2" to={workstationRouteWithQuery("accountingSecurityMaster", { securityId: row.sourceEntityId, tab: "evidence" })}>Security Master evidence</Link>
      ) : <span>{row.sourceDomain}</span>}
      {row.sourceEntityId ? <span className="break-all font-mono">{row.sourceEntityId}</span> : <span>Source identity unavailable</span>}
    </div>
  },
  {
    id: "scenario",
    label: "Scenario effect",
    render: (row) =>
      row.scenarioAdjustment ? (
        <span className="block max-w-64 truncate text-xs text-warning" title={row.scenarioAdjustment}>
          {row.scenarioAdjustment}
        </span>
      ) : (
        <span className="text-xs text-muted-foreground">{VALUE_STATE_LABELS.unavailable}</span>
      )
  }
  ];
}

export interface CashLadderScreenProps {
  fundAccountId?: string;
}

export function CashLadderScreen({ fundAccountId }: CashLadderScreenProps = {}) {
  // Threshold edits and drill selections are part of this account's evidence.
  return <AccountCashLadderScreen key={fundAccountId ?? "all-accounts"} fundAccountId={fundAccountId} />;
}

function AccountCashLadderScreen({ fundAccountId }: CashLadderScreenProps) {
  const [result, setResult] = useState<{
    requestKey: string;
    ladder: PortfolioCashLadder | null;
    status: "ready" | "error";
  } | null>(null);
  // Retain choices within this account while financial evidence remains request-bound.
  const [scenarioOptions, setScenarioOptions] = useState(() => selectScenarioOptions(null));
  const [scenarioId, setScenarioId] = useState("base");
  const [minimumCashInput, setMinimumCashInput] = useState("");
  const [appliedMinimumCash, setAppliedMinimumCash] = useState<number | undefined>(undefined);
  const [selection, setSelection] = useState<{ requestKey: string; index: number; date?: string; milestone?: string } | null>(null);
  const [evidenceSelection, setEvidenceSelection] = useState<{ requestKey: string; row: CashLadderDrillRow } | null>(null);
  const requestKey = JSON.stringify([fundAccountId, scenarioId, appliedMinimumCash]);
  const ladder = result?.requestKey === requestKey ? result.ladder : null;
  const status = result?.requestKey === requestKey ? result.status : "loading";
  const selectedBucket = selection?.requestKey === requestKey ? selection.index : null;
  const flowCard = useRef<HTMLDivElement>(null);
  const drillOrigin = useRef<HTMLAnchorElement | null>(null);
  const setSelectedBucket = (index: number | null, date?: string, milestone?: string, origin?: HTMLAnchorElement) => {
    drillOrigin.current = origin ?? null;
    setSelection(index === null ? null : { requestKey, index, date, milestone });
    setEvidenceSelection(null);
    if (origin) flowCard.current?.focus();
  };
  const minimumCashDirty = useRef(false);
  const inspectFlows = (index: number, date?: string) => {
    setSelectedBucket(index, date);
    flowCard.current?.focus();
  };

  useEffect(() => {
    const controller = new AbortController();
    setResult(null);
    setSelection(null);
    getPortfolioCashLadder(
      { scenario: scenarioId, minimumCash: appliedMinimumCash, fundAccountId },
      { signal: controller.signal }
    )
      .then((response) => {
        if (!controller.signal.aborted) {
          setResult({ requestKey, ladder: response, status: "ready" });
          setScenarioOptions(selectScenarioOptions(response));
          if (!minimumCashDirty.current) {
            setMinimumCashInput(String(response.minimumCashThreshold));
          }
        }
      })
      .catch(() => {
        if (!controller.signal.aborted) {
          setResult({ requestKey, ladder: null, status: "error" });
        }
      });
    return () => controller.abort();
  }, [requestKey, scenarioId, appliedMinimumCash, fundAccountId]);

  const chart = buildCashLadderChart(ladder);
  const activeScenario = selectActiveScenario(ladder);
  const chartEvidence: ChartEvidence[] = chart && ladder ? chart.bars.map((bar) => ({
    id: `${requestKey}:${bar.bucketStart}`,
    label: bar.label,
    asOf: ladder.asOfDate,
    values: [
      ...bar.segments.map((segment) => ({
        series: segment.source, value: segment.amount, unit: ladder.baseCurrency,
        basis: "Signed projected flows from this source in the bucket, in the ladder base currency."
      })),
      {
        series: "Cumulative cash", value: ladder.buckets[bar.index].cumulativeCash, unit: ladder.baseCurrency,
        basis: "Opening cash plus projected net flows through this bucket."
      }
    ],
    proof: { href: "#cash-ladder-contributing-flows", label: "Open contributing flows", onOpen: () => setSelectedBucket(bar.index) },
    sourceDetail: `Projection through ${bar.bucketEnd} · ${activeScenario?.displayName ?? ladder.scenarioId}${bar.breachesMinimumBalance ? " · breach during bucket" : ""}.`
  })) : [];
  if (chart?.thresholdY != null && ladder) {
    chartEvidence.push({
      id: `${requestKey}:threshold`, label: "Minimum balance marker", asOf: ladder.asOfDate,
      values: [{ series: "Minimum cash balance", value: ladder.minimumCashThreshold, unit: ladder.baseCurrency, basis: "Applied threshold for this projection." }],
      proof: { href: "#cash-ladder-threshold", label: "Open minimum-balance control" }
    });
  }
  const summaryCards = selectSummaryCards(ladder);
  const selectedDate = selection?.requestKey === requestKey ? selection.date : undefined;
  const drillRows = selectBucketContributions(ladder, selectedBucket, selectedDate);
  const selectedBucketLabel = selectedBucket !== null && ladder && selectedBucket < ladder.buckets.length
    ? selectedDate ? formatCashLadderDate(selectedDate) : ladder.buckets[selectedBucket].label
    : null;

  const dailyEvents = selectedDate && ladder?.liquidity ? [
    ladder.liquidity.firstBreachDate === selectedDate && "First breach date",
    !ladder.liquidity.minimumAtOpening && ladder.liquidity.minimumCashDate === selectedDate && "Minimum date",
    ladder.liquidity.firstRecoveryDate === selectedDate && "First recovery date"
  ].filter(Boolean).join(" · ") : null;

  function applyMinimumCash() {
    const parsed = Number(minimumCashInput);
    minimumCashDirty.current = false;
    setAppliedMinimumCash(minimumCashInput.trim() !== "" && Number.isFinite(parsed) ? parsed : undefined);
  }

  return (
    <div className="space-y-4 p-4" data-testid="cash-ladder-screen">
      <AccountBondPlanningPanel accountId={fundAccountId} />
      <BankBalanceReviewPanel accountId={fundAccountId} />
      <div className="flex flex-wrap items-center justify-between gap-3">
        <div className="flex items-center gap-3">
          <Layers3 className="size-5 text-muted-foreground" aria-hidden />
          <div>
            <h2 className="text-lg font-semibold text-foreground">Projected cash flows</h2>
            <p className="text-sm text-muted-foreground">
              Projected portfolio inflows and outflows by source, joined with opening cash and capital activity.
            </p>
            <CashForecastGuide current="portfolio" />
          </div>
        </div>
        <div className="flex flex-wrap items-center gap-2">
          {ladder ? (
            <TechnicalDetails label="Projection details">
              <dl><div><dt className="font-semibold">Engine version</dt><dd className="font-mono">{ladder.engineVersion}</dd></div></dl>
            </TechnicalDetails>
          ) : null}
          <label className="flex items-center gap-2 text-sm text-muted-foreground">
            Scenario
            <Select
              className="min-h-8 py-1 text-sm"
              value={scenarioId}
              onChange={(event) => {
                setScenarioId(event.target.value);
                setSelectedBucket(null);
              }}
              aria-label="Stress scenario"
            >
              {scenarioOptions.map((option) => (
                <option key={option.scenarioId} value={option.scenarioId}>
                  {option.displayName}
                </option>
              ))}
            </Select>
          </label>
          <label className="flex items-center gap-2 text-sm text-muted-foreground">
            Min balance
            <Input
              type="number"
              inputMode="decimal"
              step="any"
              className="min-h-8 w-28 py-1 font-mono text-sm"
              placeholder="0"
              value={minimumCashInput}
              onChange={(event) => {
                minimumCashDirty.current = true;
                setMinimumCashInput(event.target.value);
              }}
              onKeyDown={(event) => {
                if (event.key === "Enter") {
                  applyMinimumCash();
                }
              }}
              id="cash-ladder-threshold"
              aria-label="Minimum cash balance threshold"
            />
          </label>
          <Button type="button" size="sm" variant="outline" onClick={applyMinimumCash}>
            Apply threshold
          </Button>
          <Link
            to={WORKSTATION_ROUTE_CATALOG.portfolio}
            className="inline-flex items-center gap-1 text-sm text-muted-foreground hover:text-foreground"
          >
            <ArrowLeft className="size-4" aria-hidden /> Portfolio
          </Link>
        </div>
      </div>

      {status === "error" ? (
        <Card>
          <CardContent className="py-8">
            <EmptyState
              icon="inbox"
              title="Cash ladder unavailable"
              detail="The cash ladder request failed. Verify the workstation API is reachable and retry."
            />
          </CardContent>
        </Card>
      ) : null}

      {ladder && ladder.isDecisionReady !== true ? (
        <StatusBanner role="alert" tone="warning" title="Cash projection unavailable"
          detail={ladder.blockingReasons?.join(" ") || ladder.blocker?.reason || "The projection has no confirmed readiness."} />
      ) : null}

      {status === "loading" || ladder?.isDecisionReady === true ? (
        <>
          <div className="grid gap-3 md:grid-cols-2 xl:grid-cols-4">
            {summaryCards.map((card) => (
              <MetricTile
                key={card.id}
                label={card.label}
                value={card.value}
                delta={card.detail}
                tone={metricToneMap[card.tone]}
              />
            ))}
          </div>

          {ladder ? <CashLadderLiquidity ladder={ladder} selectBucket={setSelectedBucket} /> : null}

          <Card>
            <CardHeader className="pb-2">
              <div className="flex flex-wrap items-center justify-between gap-2">
                <div>
                  <CardTitle>Projected cash by bucket</CardTitle>
                  <CardDescription>
                    {ladder
                      ? `${ladder.horizonDays}-day horizon from ${formatCashLadderDate(ladder.asOfDate)} · scenario: ${activeScenario?.displayName ?? ladder.scenarioId}`
                      : "Loading projection…"}
                  </CardDescription>
                </div>
                <div className="flex flex-wrap items-center gap-3 text-xs text-muted-foreground">
                  {CASH_LADDER_SOURCE_ORDER.map((source) => (
                    <span key={source} className="inline-flex items-center gap-1.5">
                      <span
                        className="inline-block size-2.5 rounded-sm"
                        style={{ backgroundColor: SOURCE_PALETTE[sourcePaletteIndex(source)] }}
                        aria-hidden
                      />
                      {source}
                    </span>
                  ))}
                  <span className="inline-flex items-center gap-1.5">
                    <span className="inline-block h-0.5 w-4" style={{ backgroundColor: CUMULATIVE }} aria-hidden />
                    Bucket closing cash
                  </span>
                  {ladder ? (
                    <span className="inline-flex items-center gap-1.5">
                      <span className="inline-block h-0.5 w-4 border-t border-dashed" style={{ borderColor: THRESHOLD }} aria-hidden />
                      Minimum balance · {formatCashLadderThreshold(ladder.minimumCashThreshold, ladder.baseCurrency)}
                    </span>
                  ) : null}
                </div>
              </div>
            </CardHeader>
            <CardContent>
              {chart ? (
                <ChartEvidenceView label="Projected cash by bucket" evidence={chartEvidence}>
                  {(inspection) => (
                    <svg
                      viewBox={`0 0 ${CASH_LADDER_CHART_WIDTH} ${CASH_LADDER_CHART_HEIGHT}`}
                      className="w-full"
                      role="group"
                      aria-describedby={inspection.hintId}
                      aria-label="Portfolio cash ladder: stacked projected flows per bucket with cumulative cash line and minimum-balance band"
                    >
                      {chart.yTicks.map((tick) => (
                        <g key={tick.y}>
                          <line
                            x1={CASH_LADDER_CHART_PADDING.left}
                            x2={CASH_LADDER_CHART_WIDTH - CASH_LADDER_CHART_PADDING.right}
                            y1={tick.y}
                            y2={tick.y}
                            stroke={GRID}
                            strokeWidth="0.8"
                            opacity="0.55"
                          />
                          <text x={CASH_LADDER_CHART_PADDING.left - 8} y={tick.y + 3} fill={AXIS} textAnchor="end" fontSize="10">
                            {tick.label}
                          </text>
                        </g>
                      ))}

                      {chart.thresholdBand ? (
                        <rect
                          x={CASH_LADDER_CHART_PADDING.left}
                          y={chart.thresholdBand.y}
                          width={CASH_LADDER_CHART_WIDTH - CASH_LADDER_CHART_PADDING.left - CASH_LADDER_CHART_PADDING.right}
                          height={chart.thresholdBand.height}
                          fill={THRESHOLD}
                          opacity="0.08"
                        />
                      ) : null}
                      {chart.thresholdY !== null ? (
                        <line
                          x1={CASH_LADDER_CHART_PADDING.left}
                          x2={CASH_LADDER_CHART_WIDTH - CASH_LADDER_CHART_PADDING.right}
                          y1={chart.thresholdY}
                          y2={chart.thresholdY}
                          stroke={THRESHOLD}
                          strokeWidth="1.2"
                          strokeDasharray="6 3"
                        />
                      ) : null}

                      <line
                        x1={CASH_LADDER_CHART_PADDING.left}
                        x2={CASH_LADDER_CHART_WIDTH - CASH_LADDER_CHART_PADDING.right}
                        y1={chart.zeroLineY}
                        y2={chart.zeroLineY}
                        stroke={BORDER}
                        strokeWidth="1"
                      />

                      {chart.bars.map((bar) => (
                        <g key={bar.index}>
                          {bar.segments.map((segment, segmentIndex) => (
                            <rect
                              key={`${bar.index}-${segmentIndex}`}
                              x={bar.x}
                              y={segment.y}
                              width={bar.width}
                              height={segment.height}
                              fill={SOURCE_PALETTE[segment.paletteIndex]}
                              opacity={selectedBucket === null || selectedBucket === bar.index ? 0.85 : 0.35}
                            />
                          ))}
                          {bar.breachesMinimumBalance ? (
                            <rect
                              x={bar.x - 2}
                              y={CASH_LADDER_CHART_PADDING.top}
                              width={bar.width + 4}
                              height={CASH_LADDER_CHART_HEIGHT - CASH_LADDER_CHART_PADDING.top - CASH_LADDER_CHART_PADDING.bottom}
                              fill="none"
                              stroke={THRESHOLD}
                              strokeWidth="1"
                              strokeDasharray="3 2"
                              opacity="0.7"
                            />
                          ) : null}
                          <text
                            x={bar.x + bar.width / 2}
                            y={CASH_LADDER_CHART_HEIGHT - CASH_LADDER_CHART_PADDING.bottom + 14}
                            fill={AXIS}
                            textAnchor="middle"
                            fontSize="9"
                          >
                            {bar.label.split(" – ")[0]}
                          </text>
                        </g>
                      ))}

                      <polyline
                        points={chart.cumulativePoints}
                        fill="none"
                        stroke={CUMULATIVE}
                        strokeWidth="2"
                      />
                      {chart.cumulativeMarkers.map((marker, index) => (
                        <circle
                          key={index}
                          cx={marker.x}
                          cy={marker.y}
                          r={marker.breaches ? 4 : 2.5}
                          fill={marker.breaches ? THRESHOLD : CUMULATIVE}
                        />
                      ))}
                      {chart.bars.map((bar) => {
                        const slotWidth = (CASH_LADDER_CHART_WIDTH - CASH_LADDER_CHART_PADDING.left - CASH_LADDER_CHART_PADDING.right) / chart.bars.length;
                        return (
                          <ChartEvidenceMark
                            key={chartEvidence[bar.index].id}
                            inspection={inspection}
                            index={bar.index}
                            geometry={{
                              x: bar.x + (bar.width - slotWidth) / 2,
                              y: CASH_LADDER_CHART_PADDING.top,
                              width: slotWidth,
                              height: CASH_LADDER_CHART_HEIGHT - CASH_LADDER_CHART_PADDING.top - CASH_LADDER_CHART_PADDING.bottom
                            }}
                            pressed={bar.index === selectedBucket}
                            onActivate={() => setSelectedBucket(bar.index === selectedBucket && !selectedDate ? null : bar.index)}
                          />
                        );
                      })}
                      {chart.thresholdY !== null ? (
                        <ChartEvidenceMark
                          inspection={inspection}
                          index={chart.bars.length}
                          geometry={{ x: CASH_LADDER_CHART_PADDING.left, y: chart.thresholdY - 3, width: CASH_LADDER_CHART_WIDTH - CASH_LADDER_CHART_PADDING.left - CASH_LADDER_CHART_PADDING.right, height: 6 }}
                        />
                      ) : null}
                    </svg>
                  )}
                </ChartEvidenceView>
              ) : (
                <EmptyState
                  icon="chart"
                  title={status === "loading" ? "Loading cash ladder…" : "No projected flows"}
                  detail={
                    status === "loading"
                      ? "Running the portfolio projection across held positions."
                      : "No positions produced projected flows inside the horizon."
                  }
                  compact
                />
              )}
              {chart ? (
                <dl className="mt-3 grid gap-2 sm:grid-cols-2 xl:grid-cols-4" aria-label="Cash ladder bucket values">
                  {chart.bars.map((bar) => (
                    <div key={bar.index} className="rounded border border-border/60 bg-secondary/15 px-3 py-2">
                      <dt className="text-xs font-semibold text-foreground">{bar.label}</dt>
                      <dd className="mt-1 text-xs text-muted-foreground">
                        <span className="block">Net {bar.netFlowLabel}</span>
                        <span className={cn("block", bar.breachesMinimumBalance ? "font-semibold text-warning" : "")}>
                          Closing cash {bar.cumulativeLabel}{bar.breachesMinimumBalance ? " · breach during bucket" : ""}
                        </span>
                      </dd>
                    </div>
                  ))}
                </dl>
              ) : null}
            </CardContent>
          </Card>

          <div className="grid grid-cols-1 gap-4 xl:grid-cols-3">
            <Card ref={flowCard} id="cash-ladder-contributing-flows" tabIndex={-1}
              role="region" aria-label="Settlement evidence" className="min-w-0 xl:col-span-2 focus-visible:outline">
              <CardHeader className="pb-2">
                <CardTitle id="cash-ladder-flow-title" aria-live="polite">
                  {selectedBucketLabel ? `Contributing flows · ${selectedBucketLabel}` : "Contributing flows"}
                </CardTitle>
                <CardDescription>
                  {selectedBucketLabel
                    ? selectedDate ? `${selection?.milestone} · ${dailyEvents} · ${activeScenario?.displayName ?? ladder?.scenarioId}. All projected flows due that day, including offsets. The balance also reflects opening cash and prior days.`
                      : "Every flow in the selected bucket, traceable to its projection run and Security Master terms version."
                    : "Select a bar or a daily liquidity date to inspect its projected flows."}
                </CardDescription>
                {selectedDate && (
                  <Button type="button" size="sm" variant="outline" className="mb-2"
                    onClick={() => drillOrigin.current?.focus()}>Return to daily liquidity</Button>
                )}
                {selectedBucket !== null && ladder?.liquidity ? (
                  <div className="flex flex-wrap items-center gap-3">
                    {selectedDate ? (
                      <Button size="sm" variant="outline" onClick={() => inspectFlows(selectedBucket)}>Show full bucket</Button>
                    ) : null}
                    <a className="py-1 text-xs underline underline-offset-2" href="#cash-ladder-liquidity">Back to daily liquidity</a>
                  </div>
                ) : null}
              </CardHeader>
              <CardContent>
                <DenseDataTable
                  columns={drillColumns((row) => setEvidenceSelection({ requestKey, row }))}
                  rows={drillRows}
                  getRowId={(row) => row.id}
                  emptyText={
                    selectedBucketLabel
                      ? selectedDate ? "Settlement evidence unavailable for this date." : "No flows in the selected bucket."
                      : "Select a bucket in the chart to inspect its contributing flows."
                  }
                  ariaLabel="Cash ladder contributing flows"
                />
                {evidenceSelection?.requestKey === requestKey && ladder ? (
                  <CashLadderProjectionEvidence key={evidenceSelection.row.id} row={evidenceSelection.row} onClose={() => setEvidenceSelection(null)} />
                ) : null}
              </CardContent>
            </Card>

            <Card>
              <CardHeader className="pb-2">
                <CardTitle>Scenario semantics</CardTitle>
                <CardDescription>What this scenario models versus what it assumes.</CardDescription>
              </CardHeader>
              <CardContent className="space-y-3 text-sm">
                {activeScenario ? (
                  <>
                    <p className="text-muted-foreground">{activeScenario.description}</p>
                    <div>
                      <h3 className="mb-1 text-xs font-semibold uppercase tracking-wide text-success">Modeled</h3>
                      <ul className="list-disc space-y-1 pl-5 text-muted-foreground">
                        {activeScenario.modeledEffects.map((effect) => (
                          <li key={effect}>{effect}</li>
                        ))}
                      </ul>
                    </div>
                    <div>
                      <h3 className="mb-1 text-xs font-semibold uppercase tracking-wide text-warning">Assumed</h3>
                      <ul className="list-disc space-y-1 pl-5 text-muted-foreground">
                        {activeScenario.assumptions.map((assumption) => (
                          <li key={assumption}>{assumption}</li>
                        ))}
                      </ul>
                    </div>
                  </>
                ) : (
                  <p className="text-muted-foreground">Scenario details load with the ladder.</p>
                )}
                {ladder && (ladder.assumptions.length > 0 || ladder.warnings.length > 0) ? (
                  <div className="border-t pt-3">
                    {ladder.warnings.length > 0 ? (
                      <>
                        <h3 className="mb-1 text-xs font-semibold uppercase tracking-wide text-danger">Warnings</h3>
                        <ul className="list-disc space-y-1 pl-5 text-muted-foreground">
                          {ladder.warnings.map((warning) => (
                            <li key={warning}>{warning}</li>
                          ))}
                        </ul>
                      </>
                    ) : null}
                    {ladder.assumptions.length > 0 ? (
                      <>
                        <h3 className="mb-1 mt-2 text-xs font-semibold uppercase tracking-wide text-muted-foreground">
                          Ladder assumptions
                        </h3>
                        <ul className="list-disc space-y-1 pl-5 text-muted-foreground">
                          {ladder.assumptions.map((assumption) => (
                            <li key={assumption}>{assumption}</li>
                          ))}
                        </ul>
                      </>
                    ) : null}
                  </div>
                ) : null}
              </CardContent>
            </Card>
          </div>
        </>
      ) : null}
      {status !== "error" ? (
        <CashLadderPeriodComparison scenario={scenarioId} minimumCash={appliedMinimumCash} fundAccountId={fundAccountId} />
      ) : null}
      <CashInTransitPanel />
    </div>
  );
}

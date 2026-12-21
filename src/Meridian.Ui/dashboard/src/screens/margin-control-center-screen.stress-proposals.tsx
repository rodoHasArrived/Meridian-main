import { cureDeficit } from "@/screens/margin-stress-deficit";
import { TableWorkbench } from "@/components/meridian/table-workbench";
import { Button } from "@/components/ui/button";
import { Input } from "@/components/ui/input";
import { Select } from "@/components/ui/select";
import { formatMoney, formatNumber, formatPercent, VALUE_STATE_LABELS } from "@/lib/format";
import type {
  MarginStressAccountResult,
  MarginStressAdjustment,
  MarginStressAdjustmentKind,
  MarginStressProposal,
  MarginStressProposalResult,
  MarginStressRun
} from "@/types";

/** An account a proposal can adjust, with the symbols its retained statement holds. */
export interface ProposalAccountOption {
  providerId: string;
  accountId: string;
  currency: string;
  symbols: string[];
}

export interface AdjustmentDraft {
  key: number;
  kind: MarginStressAdjustmentKind;
  amount: string;
  symbol: string;
  percent: string;
}

export interface ProposalDraft {
  key: number;
  name: string;
  account: string;
  adjustments: AdjustmentDraft[];
}

export const MAX_PROPOSALS = 4;
const MAX_ADJUSTMENTS = 20;

const KIND_LABELS: Record<MarginStressAdjustmentKind, string> = {
  CashDeposit: "Deposit cash",
  CashWithdrawal: "Withdraw cash",
  ReducePosition: "Reduce position by %",
  AddPosition: "Add position (signed value)"
};

let nextKey = 1;
export function adjustmentDraft(partial: Partial<AdjustmentDraft> = {}): AdjustmentDraft {
  return { key: nextKey++, kind: "CashDeposit", amount: "", symbol: "", percent: "", ...partial };
}

export function proposalDraft(partial: Partial<ProposalDraft> = {}): ProposalDraft {
  return { key: nextKey++, name: "", account: "", adjustments: [adjustmentDraft()], ...partial };
}

export const accountKey = (providerId: string, accountId: string) => `${providerId}\u001f${accountId}`;

/** Turns proposal editor rows into request proposals. Blank or malformed inputs are errors, never zero. */
export function parseProposals(drafts: ProposalDraft[]): { proposals: MarginStressProposal[]; errors: string[] } {
  const errors: string[] = [];
  const proposals = drafts.map((item, index) => {
    const label = item.name.trim() || `Proposal ${index + 1}`;
    if (!item.name.trim()) errors.push(`Proposal ${index + 1} needs a name.`);
    const [providerId = "", accountId = ""] = item.account.split("\u001f");
    if (!providerId || !accountId) errors.push(`${label}: choose the account it adjusts.`);
    if (item.adjustments.length === 0) errors.push(`${label}: add at least one adjustment.`);
    const adjustments = item.adjustments.map((row, rowIndex): MarginStressAdjustment => {
      const where = `${label}, adjustment ${rowIndex + 1}`;
      const number = (text: string, what: string): number | null => {
        const trimmed = text.trim();
        const value = Number(trimmed);
        if (!trimmed || !Number.isFinite(value)) {
          errors.push(`${where}: ${what} must be a number.`);
          return null;
        }
        return value;
      };
      const symbol = row.symbol.trim().toUpperCase();
      switch (row.kind) {
        case "CashDeposit":
        case "CashWithdrawal": {
          const amount = number(row.amount, "the amount");
          if (amount != null && amount <= 0) errors.push(`${where}: the amount must be above zero.`);
          return { kind: row.kind, amount };
        }
        case "ReducePosition": {
          if (!symbol) errors.push(`${where}: choose a symbol.`);
          const percent = number(row.percent, "the reduction percent");
          if (percent != null && (percent <= 0 || percent > 100)) errors.push(`${where}: the reduction must be above 0% and at most 100%.`);
          return { kind: row.kind, symbol, reducePercent: percent };
        }
        case "AddPosition": {
          if (!symbol) errors.push(`${where}: enter a symbol.`);
          const amount = number(row.amount, "the market value");
          if (amount === 0) errors.push(`${where}: the market value must not be zero.`);
          return { kind: row.kind, symbol, amount };
        }
      }
    });
    return { name: item.name.trim(), providerId, accountId, adjustments } satisfies MarginStressProposal;
  });
  const seen = new Set<string>();
  for (const proposal of proposals) {
    const name = proposal.name.toLowerCase();
    if (name && seen.has(name)) errors.push(`Proposal name "${proposal.name}" is used twice.`);
    seen.add(name);
  }
  return { proposals, errors };
}

/**
 * Editor for hypothetical account adjustments. A proposal is evaluated under the same scenarios
 * and baselines as the current account; it never becomes an order, transfer or borrowing.
 */
export function ProposalEditor({ drafts, accounts, onChange }: {
  drafts: ProposalDraft[];
  accounts: ProposalAccountOption[];
  onChange: (drafts: ProposalDraft[]) => void;
}) {
  const update = (key: number, patch: Partial<ProposalDraft>) =>
    onChange(drafts.map((item) => (item.key === key ? { ...item, ...patch } : item)));
  const updateRow = (proposal: ProposalDraft, rowKey: number, patch: Partial<AdjustmentDraft>) =>
    update(proposal.key, { adjustments: proposal.adjustments.map((row) => (row.key === rowKey ? { ...row, ...patch } : row)) });

  return (
    <section className="flex flex-col gap-2" aria-label="Hypothetical proposals">
      <p className="text-xs font-medium">Proposals (hypothetical)</p>
      <p className="text-xs text-muted-foreground">
        Compare a proposed deposit, withdrawal, sale or purchase with the current account under the same scenarios.
        Trades are assumed at reported value with no costs; deposits and sale proceeds repay the margin loan first, and any
        borrowing a proposal needs is assumed, not confirmed. Nothing here places an order or moves cash.
      </p>
      {drafts.map((proposal, index) => {
        const account = accounts.find((option) => accountKey(option.providerId, option.accountId) === proposal.account);
        const listId = `proposal-symbols-${proposal.key}`;
        return (
          <fieldset key={proposal.key} className="flex flex-col gap-2 rounded-[2px] border border-border p-3" aria-label={`Proposal ${index + 1}`}>
            <div className="grid gap-2 sm:grid-cols-2">
              <label className="text-xs font-medium">
                Proposal name
                <Input className="mt-1" value={proposal.name} onChange={(event) => update(proposal.key, { name: event.target.value })} />
              </label>
              <label className="text-xs font-medium">
                Account
                <Select className="mt-1" value={proposal.account} onChange={(event) => update(proposal.key, { account: event.target.value })}>
                  <option value="">Choose an account</option>
                  {accounts.map((option) => (
                    <option key={accountKey(option.providerId, option.accountId)} value={accountKey(option.providerId, option.accountId)}>
                      {option.providerId} · {option.accountId} ({option.currency || "currency not reported"})
                    </option>
                  ))}
                </Select>
              </label>
            </div>
            <datalist id={listId}>{account?.symbols.map((symbol) => <option key={symbol} value={symbol} />)}</datalist>
            {proposal.adjustments.map((row, rowIndex) => (
              <div key={row.key} className="grid items-end gap-2 sm:grid-cols-[minmax(0,12rem)_repeat(2,minmax(0,1fr))_auto]" role="group" aria-label={`Adjustment ${rowIndex + 1}`}>
                <label className="text-xs font-medium">
                  Adjustment
                  <Select className="mt-1" value={row.kind} onChange={(event) => updateRow(proposal, row.key, { kind: event.target.value as MarginStressAdjustmentKind })}>
                    {(Object.keys(KIND_LABELS) as MarginStressAdjustmentKind[]).map((kind) => <option key={kind} value={kind}>{KIND_LABELS[kind]}</option>)}
                  </Select>
                </label>
                {row.kind === "CashDeposit" || row.kind === "CashWithdrawal" ? (
                  <label className="text-xs font-medium sm:col-span-2">
                    Amount{account?.currency ? ` (${account.currency})` : ""}
                    <Input className="mt-1" inputMode="decimal" value={row.amount} onChange={(event) => updateRow(proposal, row.key, { amount: event.target.value })} placeholder="10000" />
                  </label>
                ) : (
                  <>
                    <label className="text-xs font-medium">
                      Symbol
                      <Input className="mt-1" list={listId} value={row.symbol} onChange={(event) => updateRow(proposal, row.key, { symbol: event.target.value })} />
                    </label>
                    {row.kind === "ReducePosition" ? (
                      <label className="text-xs font-medium">
                        Reduce by %
                        <Input className="mt-1" inputMode="decimal" value={row.percent} onChange={(event) => updateRow(proposal, row.key, { percent: event.target.value })} placeholder="25" />
                      </label>
                    ) : (
                      <label className="text-xs font-medium">
                        Market value{account?.currency ? ` (${account.currency})` : ""}; negative shorts
                        <Input className="mt-1" inputMode="decimal" value={row.amount} onChange={(event) => updateRow(proposal, row.key, { amount: event.target.value })} placeholder="50000" />
                      </label>
                    )}
                  </>
                )}
                <Button type="button" size="sm" variant="outline" onClick={() => update(proposal.key, { adjustments: proposal.adjustments.filter((item) => item.key !== row.key) })} disabled={proposal.adjustments.length === 1} disabledReason="Keep at least one adjustment.">
                  Remove adjustment
                </Button>
              </div>
            ))}
            <div className="flex flex-wrap gap-2">
              <Button type="button" size="sm" variant="outline" onClick={() => update(proposal.key, { adjustments: [...proposal.adjustments, adjustmentDraft()] })} disabled={proposal.adjustments.length >= MAX_ADJUSTMENTS} disabledReason={`At most ${MAX_ADJUSTMENTS} adjustments per proposal.`}>
                Add adjustment
              </Button>
              <Button type="button" size="sm" variant="outline" onClick={() => onChange(drafts.filter((item) => item.key !== proposal.key))}>
                Remove proposal
              </Button>
            </div>
          </fieldset>
        );
      })}
      <div>
        <Button type="button" size="sm" variant="outline" onClick={() => onChange([...drafts, proposalDraft({ name: `Proposal ${drafts.length + 1}`, account: accounts.length === 1 ? accountKey(accounts[0].providerId, accounts[0].accountId) : "" })])} disabled={drafts.length >= MAX_PROPOSALS || accounts.length === 0} disabledReason={accounts.length === 0 ? "No retained account snapshot is visible to adjust." : `At most ${MAX_PROPOSALS} proposals compare in one run.`}>
          Add proposal
        </Button>
      </div>
    </section>
  );
}

/** Proposed versus current outcome under each scenario, from the same retained baseline. */
export function ProposalResults({ run }: { run: MarginStressRun }) {
  if (!run.proposals?.length) return null;
  return (
    <section className="flex flex-col gap-3" aria-label="Proposal comparison">
      <p className="text-xs font-medium">Proposals compared with the current account (hypothetical)</p>
      {run.proposals.map((result) => <ProposalComparison key={result.proposal.name} run={run} result={result} />)}
    </section>
  );
}

interface ComparisonRow {
  scenarioName: string;
  beforeHeadroom: number | null;
  afterHeadroom: number | null;
  headroomChange: number | null;
  afterFinancing: boolean;
  currentBreach: boolean | null;
  proposedBreach: boolean | null;
  financingChange: number | null;
  reverseChange: number | null;
}

// The solver classifies the exact deficit before amounts are rounded to cents.
function financingDeficit(account: MarginStressAccountResult, maintenance: boolean | null): boolean | null {
  if (account.marginLoan === 0 && account.horizonFinancingCostAtStressedRate === 0) return maintenance;
  if (account.cure?.basis !== "AfterFinancing") return null;
  return cureDeficit(account.cure.longReductionStatus);
}

function ProposalComparison({ run, result }: { run: MarginStressRun; result: MarginStressProposalResult }) {
  const { proposal } = result;
  const current = (scenarioName: string): MarginStressAccountResult | undefined =>
    run.scenarios.find((item) => item.scenario.name === scenarioName)?.accounts.find((account) =>
      account.providerId.toLowerCase() === proposal.providerId.toLowerCase() && account.accountId.toLowerCase() === proposal.accountId.toLowerCase());
  const currency = result.adjustedBaseline.currency;
  const rows: ComparisonRow[] = result.comparisons.map((comparison) => {
    const before = current(comparison.scenarioName);
    const after = comparison.proposed;
    const afterFinancing = before?.stressedHeadroomAfterFinancing != null && after.stressedHeadroomAfterFinancing != null;
    return {
      scenarioName: comparison.scenarioName,
      // One basis for both sides: after financing only when both sides computed it.
      ...(afterFinancing
        ? { afterFinancing: true, beforeHeadroom: before.stressedHeadroomAfterFinancing, afterHeadroom: after.stressedHeadroomAfterFinancing, headroomChange: comparison.headroomAfterFinancingChange }
        : { afterFinancing: false, beforeHeadroom: before?.stressedModeledHeadroom ?? null, afterHeadroom: after.stressedModeledHeadroom, headroomChange: comparison.stressedHeadroomChange }),
      currentBreach: afterFinancing ? financingDeficit(before, comparison.currentModeledBreach) : comparison.currentModeledBreach,
      proposedBreach: afterFinancing ? financingDeficit(after, comparison.proposedModeledBreach) : comparison.proposedModeledBreach,
      financingChange: comparison.stressedFinancingCostChange,
      reverseChange: comparison.uniformMoveToZeroHeadroomChangePoints
    };
  });
  return (
    <div className="flex flex-col gap-2 rounded-[2px] border border-border p-3 text-xs" aria-label={`Proposal ${proposal.name}`}>
      <p className="font-medium">{proposal.name} · {proposal.providerId} · {proposal.accountId}</p>
      <ul className="list-disc pl-5" aria-label={`Adjustments in ${proposal.name}`}>{result.appliedAdjustments.map((item) => <li key={item}>{item}</li>)}</ul>
      <p className="text-muted-foreground">
        Hypothetical equity {money(result.adjustedBaseline.reportedEquity, currency)} · loan {money(result.adjustedBaseline.providerMarginLoan, currency)} · derived from baseline {result.sourceFingerprint.slice(0, 12)}…
      </p>
      <div className="overflow-x-auto">
        <TableWorkbench<ComparisonRow>
          workbenchId="margin-stress-proposal-comparison"
          sourceKey={JSON.stringify([run.runId, proposal.name])}
          rows={rows}
          columns={[
            { id: "scenario", label: "Scenario", exportValue: (row) => row.scenarioName, render: (row) => <>{row.scenarioName}</> },
            { id: "headroom", label: "Modeled headroom: current → proposed", exportValue: (row) => row.afterHeadroom, render: (row) => <span className="font-mono tabular-nums">{money(row.beforeHeadroom, currency)} → {money(row.afterHeadroom, currency)}</span> },
            { id: "basis", label: "Headroom basis", exportValue: (row) => (row.afterFinancing ? "AfterFinancing" : "BeforeFinancing"), render: (row) => <>{row.afterFinancing ? "After horizon financing" : "Before financing (financing not computed)"}</> },
            { id: "change", label: "Change", exportValue: (row) => row.headroomChange, render: (row) => <span className="font-mono tabular-nums">{signedMoney(row.headroomChange, currency)}</span> },
            { id: "breach", label: "Deficit on shown basis", exportValue: deficitTransition, render: (row) => <>{deficitTransition(row)}</> },
            { id: "financing", label: "Financing cost change", exportValue: (row) => row.financingChange, render: (row) => <span className="font-mono tabular-nums">{signedMoney(row.financingChange, currency)}</span> },
            { id: "reverse", label: "Uniform move to zero: change", exportValue: (row) => row.reverseChange, render: (row) => <span className="font-mono tabular-nums">{row.reverseChange == null ? VALUE_STATE_LABELS.unavailable : `${formatNumber(row.reverseChange, { maximumFractionDigits: 2, signed: true })} pts`}</span> }
          ]}
          getRowId={(row) => row.scenarioName}
          getSearchText={(row) => row.scenarioName}
          completePopulation
          sourceDescription="The proposal and the current account under every scenario of this run, from the same retained baseline. Money stays in the account's reporting currency."
          exportContext={{ runId: run.runId, proposal: proposal.name, currency }}
          ariaLabel={`Scenario comparison for ${proposal.name}`}
          emptyText="No scenarios were evaluated."
        />
      </div>
      {result.warnings.length > 0 ? <ul className="list-disc pl-5 text-amber-900" aria-label={`Proposal warnings for ${proposal.name}`}>{result.warnings.map((warning) => <li key={warning}>{warning}</li>)}</ul> : null}
    </div>
  );
}

/** Smallest modeled deposit and pro-rata long sale that bring scenario headroom back to zero. */
export function cureLabel(account: MarginStressAccountResult): string {
  const cure = account.cure;
  if (!cure) return "Not computed (model before v3)";
  if (cure.basis === "Unavailable") return VALUE_STATE_LABELS.unavailable;
  if (cure.longReductionStatus === "NoDeficit") return "None needed";
  const deposit = cure.cashDepositToRestoreHeadroom == null ? "deposit unavailable" : `deposit ${formatMoney(cure.cashDepositToRestoreHeadroom, { currency: account.currency.trim() || null, decimals: 2 })}`;
  const sale = cure.longReductionStatus === "Solved"
    ? `or sell ${formatPercent(cure.proRataLongReductionPercent, { maximumFractionDigits: 6 })} of longs (${money(cure.longValueToSell, account.currency)})`
    : cure.longReductionStatus === "ExceedsLongHoldings"
      ? "selling every long is not enough"
      : cure.longReductionStatus === "ReductionDoesNotHelp"
        ? "selling longs does not help"
        : cure.longReductionStatus === "PrecisionUnrepresentable"
          ? "no sale percentage at six decimals cures exactly"
        : "no revalued longs to sell";
  return `${deposit}; ${sale}${cure.basis === "BeforeFinancing" ? " (before financing)" : ""}`;
}

function deficitTransition(row: ComparisonRow): string {
  return `${breachLabel(row.currentBreach)} → ${breachLabel(row.proposedBreach)}`;
}

function breachLabel(value: boolean | null): string {
  return value == null ? VALUE_STATE_LABELS.unavailable : value ? "Yes" : "No";
}

function money(value: number | null | undefined, currency: string | null | undefined): string {
  if (value == null) return VALUE_STATE_LABELS.unavailable;
  return currency?.trim() ? formatMoney(value, { currency }) : formatNumber(value, { maximumFractionDigits: 2 });
}

function signedMoney(value: number | null | undefined, currency: string | null | undefined): string {
  if (value == null) return VALUE_STATE_LABELS.unavailable;
  return `${value > 0 ? "+" : ""}${money(value, currency)}`;
}

import { formatDateTimeLabel } from "@/screens/accounting-screen.formatting";
import { cureDeficit } from "@/screens/margin-stress-deficit";
import { formatMoney, VALUE_STATE_LABELS } from "@/lib/format";
import type { MarginStressBaseline, MarginStressRun } from "@/types";

// In v3 each deposit repays the same loan first. With nonnegative rates, every
// cent above a scenario's solver minimum also satisfies that scenario.
function commonDeposit(run: MarginStressRun, baseline: MarginStressBaseline) {
  const { providerId, accountId, currency, providerMarginLoan } = baseline;
  const matches = (item: { providerId: string; accountId: string }) =>
    item.providerId === providerId && item.accountId === accountId;
  if (!baseline.fingerprint || !currency || providerMarginLoan == null ||
      run.baselines.filter(matches).length !== 1) return null;

  const requirements = [];
  for (const { scenario, accounts } of run.scenarios) {
    const selected = accounts.filter(matches);
    const account = selected[0];
    const rate = scenario.stressedFinancingRatePercent;
    if (selected.length !== 1 || account.currency !== currency || account.coverage !== "Complete" ||
        account.marginLoan !== Math.abs(providerMarginLoan) || account.stressedHeadroomAfterFinancing == null ||
        rate == null || !Number.isFinite(rate) || rate < 0) return null;
    const cure = account.cure;
    const amount = cure?.cashDepositToRestoreHeadroom;
    if (cure?.basis !== (account.marginLoan === 0 ? "BeforeFinancing" : "AfterFinancing") ||
        amount == null || !Number.isFinite(amount) || amount < 0 ||
        cureDeficit(cure.longReductionStatus) !== (amount > 0)) return null;
    requirements.push({ name: scenario.name, amount });
  }
  const minimum = Math.max(...requirements.map((item) => item.amount));
  return { minimum, binding: requirements.filter((item) => item.amount === minimum).map((item) => item.name) };
}

export function CommonDeposits({ run }: { run: MarginStressRun }) {
  if (run.modelId !== "meridian-linear-account-stress" || run.modelVersion !== "3" ||
      run.scenarios.length < 2 || !run.baselines.length) return null;
  return (
    <section aria-label="Common modeled deposits" className="flex flex-col gap-2 text-xs">
      <p className="font-medium">Minimum hypothetical deposit across all {run.scenarios.length} scenarios after financing</p>
      {run.baselines.map((baseline) => {
        const result = commonDeposit(run, baseline);
        return (
          <p key={baseline.fingerprint}>
            {baseline.providerId} · {baseline.accountId} · {baseline.currency} · as of {formatDateTimeLabel(baseline.asOf)} ·{" "}
            {result == null ? VALUE_STATE_LABELS.unavailable : result.minimum === 0 ? "None needed" : (
              <><strong>{formatMoney(result.minimum, { currency: baseline.currency, decimals: 2 })}</strong> · Binding scenarios — {result.binding.join(", ")}</>
            )}
          </p>
        );
      })}
      <p className="text-muted-foreground">
        Each account uses its largest modeled cash cure from this run. Requires complete coverage and nonnegative financing rates in every scenario.
        Deposits repay borrowing first. Cash availability and transfers between accounts are outside this model.
      </p>
    </section>
  );
}

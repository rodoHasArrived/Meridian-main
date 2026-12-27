import { useEffect, useRef, useState } from "react";
import { DenseDataTable } from "@/components/meridian/ui-kit-primitives";
import { Badge } from "@/components/ui/badge";
import { Button } from "@/components/ui/button";
import { FormRow } from "@/components/ui/form";
import { Select } from "@/components/ui/select";
import { StatusBanner } from "@/components/ui/status-banner";
import { compareWithActivatedConfiguration, listActivatedConfigurations, type AccountingConfigurationScope } from "@/lib/api/posting-rule-evidence.api";
import { formatCurrencyAmount } from "@/lib/format";
import { formatDateTimeLabel } from "@/screens/accounting-screen.formatting";
import type {
  AccountingConfigurationImpact,
  AccountingConfigurationRevisionSummary,
  AccountingScenarioImpact,
  AccountingScenarioImpactKind
} from "@/types/posting-rule-evidence";

const IMPACTS: Record<AccountingScenarioImpactKind, { label: string; tone: "outline" | "warning" | "danger" | "success" }> = {
  Unchanged: { label: "No change", tone: "outline" },
  RuleSelectionChanged: { label: "Different rule, same journal", tone: "warning" },
  JournalChanged: { label: "Different journal", tone: "warning" },
  AccountMappingChanged: { label: "Account reclassified", tone: "warning" },
  NewlyBlocked: { label: "Would stop posting", tone: "danger" },
  NewlyPostable: { label: "Would start posting", tone: "success" },
  BlockedInBoth: { label: "Cannot post in either", tone: "outline" }
};

const amount = (value: number | null, currency: string) =>
  value === null ? "no line" : formatCurrencyAmount(value, currency, { showCode: true });

function impactDetails(scenario: AccountingScenarioImpact): string[] {
  const rule = (id: string | null, version: string | null) => id ? `${id} ${version ?? ""}`.trim() : "no rule";
  const before = rule(scenario.baselineSelectedRuleId, scenario.baselineSelectedRuleVersion);
  const after = rule(scenario.candidateSelectedRuleId, scenario.candidateSelectedRuleVersion);
  return [
    ...(before === after ? [] : [`Rule: ${before} → ${after}`]),
    ...scenario.lineDifferences.map((line) =>
      `${line.side} ${line.accountPath}: ${amount(line.baselineAmount, line.currency)} → ${amount(line.candidateAmount, line.currency)}`),
    ...scenario.affectedAccountMappings.map((account) => account.baselineAccountType === account.candidateAccountType
      ? `${account.accountPath}: name, instrument or financial account changed`
      : `${account.accountPath}: ${account.baselineAccountType ?? "none"} → ${account.candidateAccountType ?? "none"}`),
    ...(scenario.candidateBlockingIssueCodes.length ? [`Blocked by ${scenario.candidateBlockingIssueCodes.join(", ")}`] : [])
  ];
}

/** Shows what the saved, possibly unactivated, configuration would do to journals. Changes nothing. */
export function RuleChangeImpactPanel({ scope, configurationUpdatedAt }: { scope: AccountingConfigurationScope; configurationUpdatedAt: string }) {
  const [impact, setImpact] = useState<AccountingConfigurationImpact | null>(null);
  const [revisions, setRevisions] = useState<AccountingConfigurationRevisionSummary[]>([]);
  const [baseline, setBaseline] = useState("");
  const [busy, setBusy] = useState(false);
  const [failed, setFailed] = useState(false);
  const inFlight = useRef<AbortController | null>(null);

  // A result describes one saved configuration. Another scope or a later save makes it wrong.
  useEffect(() => {
    setImpact(null);
    setFailed(false);
    setBusy(false);
    return () => inFlight.current?.abort();
  }, [scope.fundProfileId, scope.ledgerBookId, configurationUpdatedAt]);
  useEffect(() => {
    setBaseline("");
    setRevisions([]);
  }, [scope.fundProfileId, scope.ledgerBookId]);

  const compare = async (version: string) => {
    inFlight.current?.abort();
    const controller = new AbortController();
    inFlight.current = controller;
    setBaseline(version);
    setBusy(true);
    setFailed(false);
    setImpact(null);
    try {
      const [available, result] = await Promise.all([
        listActivatedConfigurations(scope, { signal: controller.signal }),
        compareWithActivatedConfiguration(scope, version || null, { signal: controller.signal })
      ]);
      if (controller.signal.aborted) return;
      setRevisions(available);
      setImpact(result);
    } catch {
      if (!controller.signal.aborted) setFailed(true);
    } finally {
      if (!controller.signal.aborted) setBusy(false);
    }
  };

  const changed = impact?.scenarios.filter((scenario) => scenario.impact !== "Unchanged" && scenario.impact !== "BlockedInBoth") ?? [];
  return (
    <div className="rounded-lg border border-border/70 bg-background p-3" role="region" aria-label="Effect of unactivated changes" aria-busy={busy}>
      <div className="flex flex-wrap items-center justify-between gap-2">
        <div>
          <div className="font-semibold text-foreground">Effect of unactivated changes</div>
          <div className="mt-1 text-xs text-muted-foreground">Runs the saved test cases under the activated and the saved configuration. Nothing is posted or activated.</div>
        </div>
        <Button size="sm" variant="outline" busy={busy} busyLabel="Comparing" onClick={() => void compare(baseline)}>Compare journals</Button>
      </div>
      {revisions.length > 1 ? (
        <FormRow label="Compare with" labelFor="rule-impact-baseline" className="mt-3 max-w-md">
          <Select id="rule-impact-baseline" value={baseline} disabled={busy} onChange={(event) => void compare(event.target.value)}>
            <option value="">Latest activation</option>
            {[...revisions].reverse().slice(1).map((revision) => (
              <option key={revision.configurationVersion} value={revision.configurationVersion}>Activated {formatDateTimeLabel(revision.activatedAtUtc)}</option>
            ))}
          </Select>
        </FormRow>
      ) : null}
      {failed ? <StatusBanner className="mt-3" role="alert" tone="danger" title="Comparison failed" detail="The configurations could not be compared. Try again." /> : null}
      {impact ? (
        <div className="mt-3 space-y-3">
          <p role="status" className="text-sm text-foreground">
            {impact.baseline ? `Compared with the configuration activated ${formatDateTimeLabel(impact.baseline.activatedAtUtc)}. ` : ""}
            {impact.candidateMatchesBaseline
              ? "The two configurations are identical."
              : `${changed.length} of ${impact.scenarios.length} test cases would change.`}
          </p>
          {impact.issues.map((issue) => (
            <StatusBanner key={issue.code} tone={issue.severity === "Critical" ? "danger" : "warning"} title={issue.message} detail={issue.suggestedAction} />
          ))}
          {impact.scenarios.length > 0 ? (
            <DenseDataTable<AccountingScenarioImpact>
              ariaLabel="Test case results under both configurations"
              emptyText="No test cases were compared."
              rows={impact.scenarios}
              getRowId={(scenario) => scenario.scenarioId}
              columns={[
                { id: "scenario", label: "Test case", rowHeader: true, render: (scenario) => scenario.displayName },
                { id: "impact", label: "Effect", render: (scenario) => <Badge variant={IMPACTS[scenario.impact].tone}>{IMPACTS[scenario.impact].label}</Badge> },
                { id: "details", label: "Activated → saved", render: (scenario) => impactDetails(scenario).map((detail) => <div key={detail}>{detail}</div>) }
              ]}
            />
          ) : null}
        </div>
      ) : null}
    </div>
  );
}

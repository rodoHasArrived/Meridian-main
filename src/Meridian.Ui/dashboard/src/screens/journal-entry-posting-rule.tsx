import { useEffect, useState } from "react";
import { Badge } from "@/components/ui/badge";
import { Card, CardContent, CardDescription, CardHeader, CardTitle } from "@/components/ui/card";
import { PanelReload } from "@/components/ui/panel-reload";
import { StatusBanner } from "@/components/ui/status-banner";
import { TechnicalDetails } from "@/components/ui/technical-details";
import { getPostedJournalRule } from "@/lib/api/posting-rule-evidence.api";
import { VALUE_STATE_LABELS } from "@/lib/format";
import { PostingRuleActivationBanner } from "@/screens/posting-rule-activation";
import type { PostedJournalRuleComparison, PostedJournalRuleLineage, PostedJournalRuleLineageState } from "@/types/posting-rule-evidence";

const STATES: Record<PostedJournalRuleLineageState, { label: string; tone: "success" | "warning" | "danger" | "outline" }> = {
  DefinitionRetained: { label: "Definition confirmed", tone: "success" },
  LabelOnly: { label: "Name and version only", tone: "warning" },
  DefinitionUnavailable: { label: "Definition unavailable", tone: "danger" },
  RuleNotRecorded: { label: "No rule recorded", tone: "outline" }
};

function comparisonText(comparison: PostedJournalRuleComparison, currentVersion: string | null): string | null {
  switch (comparison) {
    case "Unchanged": return "The rule is the same today.";
    case "Changed": return `The rule has changed since; today's version is ${currentVersion ?? "not labelled"}. This journal is not affected.`;
    case "Archived": return "The rule has been archived since. This journal is not affected.";
    case "Removed": return "The rule no longer exists in today's configuration. This journal is not affected.";
    default: return null;
  }
}

/** The posting rule behind a posted journal, from evidence recorded at posting and activated configurations. */
export function JournalEntryPostingRule({ ledgerBookId, periodId, journalEntryId }: { ledgerBookId: string; periodId: string; journalEntryId: string }) {
  const [result, setResult] = useState<PostedJournalRuleLineage | null>(null);
  const [loading, setLoading] = useState(true);
  const [failed, setFailed] = useState(false);
  const [refreshVersion, setRefreshVersion] = useState(0);

  useEffect(() => {
    const controller = new AbortController();
    setLoading(true);
    setFailed(false);
    getPostedJournalRule({ ledgerBookId, periodId, journalEntryId }, { signal: controller.signal })
      .then((response) => { if (!controller.signal.aborted) setResult(response); })
      .catch(() => {
        if (controller.signal.aborted) return;
        setResult(null);
        setFailed(true);
      })
      .finally(() => { if (!controller.signal.aborted) setLoading(false); });
    return () => controller.abort();
  }, [journalEntryId, ledgerBookId, periodId, refreshVersion]);

  // Manual and other rule-free journals have nothing to explain here.
  if (!failed && result?.state === "RuleNotRecorded") return null;

  const comparison = result ? comparisonText(result.currentComparison, result.currentRuleVersion) : null;
  return (
    <Card className="panel-surface" aria-labelledby="journal-posting-rule-title">
      <CardHeader>
        <div className="flex flex-wrap items-center justify-between gap-3">
          <CardTitle id="journal-posting-rule-title">Posting rule</CardTitle>
          <PanelReload reload={() => { if (!loading) setRefreshVersion((value) => value + 1); }} failed={failed} busy={loading} what="posting rule" />
        </div>
        <CardDescription>The rule that produced this journal, as recorded when it was posted.</CardDescription>
      </CardHeader>
      <CardContent className="space-y-3" aria-busy={loading}>
        {failed ? (
          <StatusBanner role="alert" tone="danger" title="Posting rule unavailable" detail="The rule evidence for this journal could not be loaded." />
        ) : !result ? (
          <p role="status" className="text-sm text-muted-foreground">Loading posting rule…</p>
        ) : (
          <>
            <div className="flex flex-wrap items-center gap-2 text-sm">
              <span className="font-semibold text-foreground">{result.rule?.displayName ?? result.ruleId ?? "Unknown rule"}</span>
              {result.ruleVersion ? <span className="font-mono text-xs text-muted-foreground">{result.ruleVersion}</span> : null}
              <Badge variant={STATES[result.state].tone}>{STATES[result.state].label}</Badge>
            </div>
            {result.evidence ? <PostingRuleActivationBanner evidence={result.evidence} /> : null}
            {result.state !== "DefinitionRetained" ? <p className="text-sm text-muted-foreground">{result.summary}</p> : null}
            {comparison ? <p className="text-sm text-muted-foreground">{comparison}</p> : null}
            {result.rule?.generatedPostings?.length ? (
              <ul className="space-y-1 text-sm" aria-label="Accounts this rule posts to">
                {result.rule.generatedPostings.map((line) => (
                  <li key={line.lineId}>{line.side} {line.accountPath}</li>
                ))}
              </ul>
            ) : null}
            <TechnicalDetails label="Rule evidence">
              <dl className="grid gap-2 break-all text-xs text-muted-foreground">
                <div><dt className="font-semibold">Rule</dt><dd className="font-mono">{result.ruleId ?? VALUE_STATE_LABELS.unavailable}</dd></div>
                <div><dt className="font-semibold">Definition read from</dt><dd className="font-mono">{result.ruleConfigurationVersion ?? (result.rule ? "This journal" : VALUE_STATE_LABELS.unavailable)}</dd></div>
                <div><dt className="font-semibold">Definition digest at posting</dt><dd className="font-mono">{result.evidence?.ruleDefinitionDigest ?? VALUE_STATE_LABELS.unavailable}</dd></div>
              </dl>
            </TechnicalDetails>
          </>
        )}
      </CardContent>
    </Card>
  );
}

import { StatusBanner } from "@/components/ui/status-banner";
import type { PostingRuleEvidence } from "@/types/posting-rule-evidence";

const STANDING_TITLES: Record<PostingRuleEvidence["standing"], string> = {
  Activated: "This rule was activated",
  MatchesActivated: "The activated configuration gives the same journal",
  DiffersFromActivated: "This journal uses rule edits that were not activated",
  NoActivatedRevision: "No activated configuration to compare with"
};

/** Says whether the rule behind a journal was activated and, when it was not, what differs. */
export function PostingRuleActivationBanner({ evidence }: { evidence: PostingRuleEvidence }) {
  const activated = evidence.standing === "Activated" || evidence.standing === "MatchesActivated";
  return (
    <StatusBanner
      role="status"
      tone={activated ? "success" : "warning"}
      title={STANDING_TITLES[evidence.standing] ?? "Rule activation is unknown"}
      detail={
        <>
          <div>{evidence.ruleId} {evidence.ruleVersion}</div>
          {evidence.differencesFromActivated.map((difference) => <div key={difference}>{difference}</div>)}
        </>
      }
    />
  );
}

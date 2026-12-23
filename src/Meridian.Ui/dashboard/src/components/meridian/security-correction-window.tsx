import { Checkbox } from "@/components/ui/checkbox";
import { AsOfText } from "@/components/ui/as-of-text";
import type { SecurityCorrectionWindow } from "@/lib/api/security-master-workbench.api";

/**
 * How long a correction applies, and which other terms it restates (ADR-034). The confirmation shows
 * only when `onSeenChange` is given; approval and publication send the end date it confirms.
 */
export function SecurityCorrectionWindowNotice({ correction, seen = false, onSeenChange }: {
  correction: SecurityCorrectionWindow | null;
  seen?: boolean;
  onSeenChange?: (seen: boolean) => void;
}) {
  if (!correction) return null;
  return (
    <>
      {correction.governsUntil ? (
        <div role="note" aria-label="How long this correction applies" className="space-y-1 rounded border border-warning p-3 text-sm">
          <p className="font-medium">
            This correction applies from <AsOfText value={correction.governsFrom} /> until <AsOfText value={correction.governsUntil} />.
          </p>
          <p>
            Version {correction.endedByVersion} takes over on that date
            {correction.valueAfterEnd ? <> with <code className="break-all">{correction.valueAfterEnd}</code></> : null}.
            {onSeenChange ? " After publication you can carry the value forward past it from the review inbox." : null}
          </p>
          {onSeenChange ? (
            <Checkbox checked={seen} onCheckedChange={onSeenChange} label="I have seen that this correction stops applying on that date." />
          ) : null}
        </div>
      ) : null}
      {correction.otherTermsRestated.length > 0 ? (
        <p role="note" className="rounded border border-warning p-3 text-sm">
          Publishing also applies today&rsquo;s value of these terms from the effective date: {correction.otherTermsRestated.join(", ")}.
        </p>
      ) : null}
    </>
  );
}

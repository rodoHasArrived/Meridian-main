// Says when other saved definitions already used the instruments and days a run just read. It is a
// notice: it blocks nothing and is not part of any figure on the screen.
import { Callout } from "@/components/ui/callout";
import { pluralizeCount } from "@/lib/format";
import type { StrategyBuilderWindowUse } from "@/types";

/** The sentences to show, or an empty list when nothing is on record for another definition. */
export function describeWindowUse(use: StrategyBuilderWindowUse | null | undefined): string[] {
  if (!use) return [];
  const lines: string[] = [];
  if (use.definitions > 0) {
    lines.push(`This window was already used by ${pluralizeCount(use.definitions, "other definition")} / ${pluralizeCount(use.variants, "variant")} that share an instrument and at least one day with this run.`);
  }
  if (use.definitionsWithoutWindow > 0) {
    lines.push(`${pluralizeCount(use.definitionsWithoutWindow, "other definition")} also ${use.definitionsWithoutWindow === 1 ? "has" : "have"} ${pluralizeCount(use.variantsWithoutWindow, "earlier variant")} counted before dates were noted. Whether they used this window is not known.`);
  }
  if (use.unreadableDefinitions > 0) {
    lines.push(`The count for ${pluralizeCount(use.unreadableDefinitions, "other definition")} could not be read, so its use of this window is not known.`);
  }
  if (lines.length > 0) {
    lines.push("The more ideas are tried on one window, the likelier one looks good by luck. The figures here do not allow for other definitions.");
  }
  return lines;
}

export function WindowUseNotice({ use }: { use?: StrategyBuilderWindowUse | null }) {
  const lines = describeWindowUse(use);
  if (lines.length === 0) return null;
  return (
    <div data-testid="strategy-builder-window-use">
      <Callout tone="info" title="Earlier use of this window">
        {lines.map((line) => <p key={line}>{line}</p>)}
      </Callout>
    </div>
  );
}

import { VALUE_STATE_LABELS } from "@/lib/format";
import { useId, type ReactNode } from "react";
import { ChevronDown } from "lucide-react";
import {
  buildOperatingScopeAttention,
  buildOperatingScopeBarSegments,
  type AppShellOperatingScopeQueryKey,
  type AppShellOperatingScopeState,
  type OperatingScopeApplicability,
  type OperatingScopeValueLabels
} from "@/app-shell.operating-scope";
import { cn } from "@/lib/utils";

/**
 * The operating scope as a permanent, labelled part of the top bar. With nothing narrowed it reads
 * `Scope  All authorized scopes`; otherwise it lists only the fields that are set
 * (`Scope  Fund Alpha › Period 2026-05`), so an unscoped view never looks like an empty one and a
 * narrowed one shows exactly what narrows it. Ids show as names when `valueLabels` supplies them. It is shown on every route (the scope still carries
 * on a page that does not filter by it) and opens the shell's scope picker. A set dimension the
 * current screen does not filter by stays in the bar, muted, so a carried scope is never invisible.
 * A required dimension that is not set ("Run required for Run ledger", "Account required to trade")
 * and a set dimension the screen cannot use ("Selected account unavailable") are stated in words
 * beside the bar, with the action that fixes them, rather than only inside the picker.
 */
const UNSCOPED_LABEL = "All authorized scopes";

function focusScopeControl(id: string) {
  const target = document.getElementById(id);
  target?.scrollIntoView?.({ block: "center" });
  target?.focus();
}

export function OperatingScopeBar({
  operatingScope,
  onEditOperatingScope,
  scopeDimensionsInEffect,
  scopeApplicability,
  valueLabels,
  accountPicker,
  accountRequiredTo
}: {
  operatingScope: AppShellOperatingScopeState;
  onEditOperatingScope?: () => void;
  scopeDimensionsInEffect?: AppShellOperatingScopeQueryKey[];
  scopeApplicability?: OperatingScopeApplicability;
  valueLabels?: OperatingScopeValueLabels;
  /** The inline account step for a workspace that needs one account (see ScopeBarAccountPicker). */
  accountPicker?: ReactNode;
  /** What this workspace needs one fund account for ("trade"); shows "Account required to …" while none is set. */
  accountRequiredTo?: string;
}) {
  const applicabilityId = useId();
  const allSegments = buildOperatingScopeBarSegments(operatingScope, scopeDimensionsInEffect, valueLabels)
    .map((segment) => scopeApplicability && segment.isSet
      ? { ...segment, applied: scopeApplicability[segment.id].status === "applied" } : segment);
  const unscoped = !allSegments.some((segment) => segment.isSet);
  const segments = allSegments.filter((segment) => segment.isSet);
  const applied = segments.filter((segment) => segment.isSet && segment.applied);
  const unavailable = segments.filter((segment) => scopeApplicability?.[segment.id].status === "unavailable");
  const retained = segments.filter((segment) => !segment.applied && !unavailable.includes(segment));
  const statusLabel = (segment: (typeof segments)[number]) => unavailable.includes(segment) ? VALUE_STATE_LABELS.unavailable : "Retained";
  const spoken = unscoped ? UNSCOPED_LABEL : segments.map((segment) =>
    [segment.label, segment.value, !segment.applied && statusLabel(segment)].filter(Boolean).join(" ")
  ).join(", ");
  const attention = buildOperatingScopeAttention(scopeApplicability, {
    fundAccountId: operatingScope.fundAccountId,
    accountRequiredTo
  });
  const describe = (items: typeof segments) => items.map((segment) => `${segment.label} ${segment.value}`).join(", ");
  const explainScope = retained.length > 0 || unavailable.length > 0 || (scopeApplicability && applied.length > 0);
  const description = (segment: (typeof segments)[number]) => {
    const evidence = scopeApplicability?.[segment.id];
    if (evidence?.status === "unavailable") return `${segment.label} scope unavailable for ${evidence.dataset}`;
    if (!segment.applied) return `${segment.label}: carried, but not applied on this screen`;
    return evidence?.dataset ? `${segment.label} applies to ${evidence.dataset}` : `${segment.label}: applied here`;
  };

  const value = (
    <>
      <span className="operating-scope-bar-label" aria-hidden="true">Scope</span>{" "}
      <span className="operating-scope-bar-segments" aria-hidden="true">
        {unscoped ? (
          <span className="operating-scope-bar-segment" title="Not narrowed: covers everything you are authorized to see, and each screen's default date range">
            <span className="operating-scope-bar-value">{UNSCOPED_LABEL}</span>
          </span>
        ) : null}
        {segments.map((segment, index) => (
          <span
            key={segment.id}
            className={cn(
              "operating-scope-bar-segment",
              !segment.applied && "operating-scope-bar-segment-retained",
              unavailable.includes(segment) && "operating-scope-bar-segment-unavailable"
            )}
            title={description(segment)}
          >
            {index > 0 ? <span className="operating-scope-bar-sep"> › </span> : null}
            <span className="operating-scope-bar-dimension">{segment.label}</span>{" "}
            <span className="operating-scope-bar-value">{segment.value}</span>
            {!segment.applied ? (
              <span className="text-xs text-muted-foreground"> {statusLabel(segment)}</span>
            ) : null}
          </span>
        ))}
      </span>
    </>
  );

  return (
    <section className="operating-scope-bar" aria-label="Operating scope bar">
      {explainScope ? (
        <p id={applicabilityId} className="sr-only">
          {applied.length > 0
            ? scopeApplicability ? applied.map((segment) => description(segment)).join(". ") + "." : `Applied on this screen: ${describe(applied)}.`
            : "No selected scope dimensions apply on this screen."}
          {retained.length > 0 ? ` Retained for other screens: ${describe(retained)}.` : null}
          {unavailable.length > 0 ? ` Scope unavailable: ${describe(unavailable)}.` : null}
        </p>
      ) : null}
      {onEditOperatingScope ? (
        <button
          type="button"
          className="operating-scope-bar-button"
          onClick={onEditOperatingScope}
          aria-label={`Operating scope: ${spoken}`}
          aria-describedby={explainScope ? applicabilityId : undefined}
          aria-haspopup="dialog"
          title="Change operating scope"
        >
          {value}
          <ChevronDown className="h-3.5 w-3.5 shrink-0" aria-hidden="true" />
        </button>
      ) : (
        <span
          className="operating-scope-bar-button operating-scope-bar-static"
          role="group"
          aria-label={`Operating scope: ${spoken}`}
          aria-describedby={explainScope ? applicabilityId : undefined}
        >
          {value}
        </span>
      )}
      {attention.map((item) => (
        <span
          key={`${item.kind}-${item.id}`}
          className={cn("operating-scope-bar-attention", `operating-scope-bar-attention-${item.kind}`)}
          data-scope-attention={item.kind}
          title={item.detail}
        >
          <span className="operating-scope-bar-attention-label">{item.label}</span>
          {/* The inline account picker is the action for a required account when it is shown. */}
          {/* A run is chosen in the screen's own run selector, so that action moves focus there. */}
          {item.focusTargetId ? (
            <button type="button" className="operating-scope-bar-attention-action" onClick={() => focusScopeControl(item.focusTargetId!)} aria-label={`${item.actionLabel}: ${item.label}`} aria-controls={item.focusTargetId}>
              {item.actionLabel}
            </button>
          ) : onEditOperatingScope && !(item.id === "fundAccountId" && item.kind === "required" && accountPicker) ? (
            <button type="button" className="operating-scope-bar-attention-action" onClick={onEditOperatingScope} aria-label={`${item.actionLabel}: ${item.label}`}>
              {item.actionLabel}
            </button>
          ) : null}
        </span>
      ))}
      {accountPicker}
    </section>
  );
}

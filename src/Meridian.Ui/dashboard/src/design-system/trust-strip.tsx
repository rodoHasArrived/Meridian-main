import { ChevronDown } from "lucide-react";
import { useId } from "react";
import { Link } from "react-router-dom";
import type { AppShellAttentionState, AppShellTrustStripState, AppShellWorkflowContinuityViewModel } from "@/app-shell.view-model";
import { buildDataProvenanceBadgeViewModel, type DataProvenanceKind } from "@/app-shell.data-provenance-badge";
import { DataProvenanceBanner } from "@/components/meridian/data-provenance-banner";
import { cn } from "@/lib/utils";
import { DesignSystemBadge } from "@/design-system/primitives/badge";

const trustToneRank = { ready: 0, pending: 1, review: 2, blocked: 3 } as const;

/**
 * One masthead disclosure for environment, persistent data provenance and the worst workstation
 * issue. Its attention headline uses the same state as Today, page status rows and the footer;
 * source details and recovery links remain inspectable without repeating separate chrome.
 * The execution-environment badge (LIVE, PAPER, RESEARCH, UNKNOWN) is always in the summary, never
 * only inside the collapsed details, and the provenance chip beside it qualifies the data: a LIVE
 * session showing seeded, simulated, sample or unknown data keeps both visible. This section is
 * the one live region for both, so the chip inside it does not announce separately.
 */
/** Preserve the optional adapter API without promoting a session environment to data evidence. */
export function trustStripProvenance(viewModel: AppShellTrustStripState): DataProvenanceKind {
  const retainedSource = viewModel.items.find((item) => item.id === "source")?.value.trim().toLowerCase();
  const qualifier = retainedSource ?? viewModel.environment.dataLabel?.trim().toLowerCase();
  switch (qualifier) {
    case "real": return retainedSource === "real" ? "real" : "unknown";
    case "seeded": return "seeded";
    case "simulated": return "simulated";
    case "sample": return "sample";
    default: return "unknown";
  }
}

export function DesignSystemTrustStrip({
  viewModel,
  provenance = trustStripProvenance(viewModel),
  onRetryLiveData,
  retryBusy = false,
  decisionBrief,
  attention
}: {
  viewModel: AppShellTrustStripState;
  provenance?: DataProvenanceKind;
  onRetryLiveData?: () => void;
  retryBusy?: boolean;
  decisionBrief?: AppShellWorkflowContinuityViewModel["decisionBrief"];
  attention?: AppShellAttentionState;
}) {
  const summaryDescriptionId = useId();
  const attentionDescriptionId = useId();
  const mode = viewModel.items.find((item) => item.id === "mode")?.value ?? "Unknown mode";
  const source = viewModel.items.find((item) => item.id === "source")?.value ?? "Unknown source";
  const provider = viewModel.items.find((item) => item.id === "providers");
  const childTone = viewModel.items.reduce<(typeof viewModel.items)[number]["tone"]>(
    (current, item) => trustToneRank[item.tone] > trustToneRank[current] ? item.tone : current,
    "ready"
  );
  const briefTone = attention?.tone ?? decisionBrief?.statusTone ?? "ready";
  const provenanceTone = provenance === "real" ? "ready" : "review";
  const summaryTone = ([childTone, briefTone, provenanceTone] as const).reduce<typeof childTone>((current, tone) =>
    trustToneRank[tone] > trustToneRank[current] ? tone : current, "ready");
  const badge = buildDataProvenanceBadgeViewModel({ provenance });
  const summaryValue = provenance !== "real"
    ? provider && provider.tone !== "ready" ? provider.value : badge.headline
    : provider && provider.tone !== "ready"
    ? `${mode} · ${source} · ${provider.value}`
    : `${mode} · ${source}`;
  const headline = attention && !attention.clear ? attention.title : decisionBrief && decisionBrief.statusTone !== "ready" ? decisionBrief.title : summaryValue;
  const statusLabel = attention?.statusLabel ?? decisionBrief?.statusLabel;
  const summaryAriaLabel = `Environment, provenance, and provider health. ${attention?.ariaLabel ?? ""} ${badge.ariaLabel} ${decisionBrief ? `${decisionBrief.statusLabel}: ${decisionBrief.title}. ` : ""}${viewModel.items.map((item) => item.ariaLabel).join(" ")}`;

  return (
    <section
      className="workstation-trust-strip mds-trust-strip"
      aria-label={viewModel.ariaLabel}
      aria-live="polite"
      aria-atomic="true"
      data-design-system-component="Status"
    >
      <span id={summaryDescriptionId} className="sr-only">{summaryAriaLabel}</span>
      {attention ? <span id={attentionDescriptionId} className="sr-only">{attention.ariaLabel}</span> : null}
      <details className="workstation-trust-details" onKeyDown={(event) => {
        if (event.key === "Escape") {
          event.currentTarget.open = false;
          event.currentTarget.querySelector("summary")?.focus();
        }
      }}>
        <summary
          className={cn(
            "workstation-trust-summary",
            `workstation-trust-item-${summaryTone}`,
            `mds-status--${summaryTone}`
          )}
          aria-describedby={summaryDescriptionId}
        >
          <DesignSystemBadge className="workstation-trust-environment" variant={viewModel.environment.variant} dot data-environment={viewModel.environment.variant}>{viewModel.environment.label}</DesignSystemBadge>
          <DataProvenanceBanner provenance={provenance} compact />
          {statusLabel ? <span className="workstation-trust-blocker">{statusLabel}</span> : null}
          <span className="workstation-trust-value" title={headline}>
            {headline}
          </span>
          <ChevronDown className="workstation-trust-chevron h-3.5 w-3.5" aria-hidden="true" />
        </summary>
        <div
          className="workstation-trust-menu"
          role="group"
          aria-label="Environment, provenance, and provider details"
        >
          {badge.visible ? <p className="workstation-trust-detail">{badge.headline}. {badge.detail}</p> : null}
          {provenance === "unknown" && onRetryLiveData ? (
            <button type="button" className="workstation-trust-retry" disabled={retryBusy} onClick={onRetryLiveData}
              aria-label={retryBusy ? "Retrying live Meridian workspace data" : "Retry live Meridian workspace data"}>
              {retryBusy ? "Retrying live data" : "Retry live data"}
            </button>
          ) : null}
          {attention ? <Link to={attention.href} className="workstation-trust-item" aria-label={`${attention.statusLabel} ${attention.title}`} aria-describedby={attentionDescriptionId} data-attention-tone={attention.tone}>
            <span className="workstation-trust-label">{attention.statusLabel}</span>
            <span className="workstation-trust-value">{attention.title}</span>
          </Link> : null}
          {decisionBrief ? (
            <Link to={decisionBrief.actionHref} className="workstation-trust-item" aria-label={decisionBrief.actionAriaLabel}>
              <span className="workstation-trust-label">{decisionBrief.statusLabel}</span>
              <span className="workstation-trust-value">{decisionBrief.title}</span>
              <span className="workstation-trust-detail">{decisionBrief.summary}</span>
              <span className="workstation-trust-detail">{decisionBrief.actionLabel}</span>
            </Link>
          ) : null}
          {viewModel.items.map((item) => {
            const content = (
              <>
                <span className="workstation-trust-label">{item.label}</span>
                <span className="workstation-trust-value">{item.value}</span>
                <span className="workstation-trust-detail">{item.detail}</span>
              </>
            );

            return item.href ? (
              <Link
                key={item.id}
                to={item.href}
                className={cn(
                  "workstation-trust-item",
                  `workstation-trust-item-${item.tone}`,
                  `mds-status--${item.tone}`
                )}
                aria-label={`${item.ariaLabel} ${item.actionLabel}.`}
                data-trust-strip-item={item.id}
                data-trust-strip-tone={item.tone}
              >
                {content}
              </Link>
            ) : (
              <span
                key={item.id}
                className={cn(
                  "workstation-trust-item",
                  `workstation-trust-item-${item.tone}`,
                  `mds-status--${item.tone}`
                )}
                aria-label={item.ariaLabel}
                data-trust-strip-item={item.id}
                data-trust-strip-tone={item.tone}
              >
                {content}
              </span>
            );
          })}
        </div>
      </details>
    </section>
  );
}

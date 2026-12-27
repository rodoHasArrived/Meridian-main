import { useId, type ReactNode } from "react";
import { Menu, PanelLeftClose, PanelLeftOpen, Search } from "lucide-react";
import { Link } from "react-router-dom";
import { DesignSystemTrustStrip, trustStripProvenance } from "@/design-system/trust-strip";
import type { AppShellAttentionState, AppShellTrustStripState, AppShellWorkflowContinuityViewModel } from "@/app-shell.view-model";
import type { DataProvenanceKind } from "@/app-shell.data-provenance-badge";
import type { SessionInfo } from "@/types";

export interface DesignSystemMastheadCommandTrigger {
  label: string;
  placeholder: string;
  shortcutLabel: string;
  controlsId: string;
  expanded: boolean;
  hasPopup: "dialog";
}

export interface DesignSystemMastheadProps {
  brandMarkSrc: string;
  /** The Daily Control Tower route the brand links to, with the operating scope it carries. */
  homeRoute?: string;
  workspaceLabel: string;
  navOpen: boolean;
  compactRail?: boolean;
  onToggleRail?: () => void;
  onOpenNavigation: () => void;
  commandTrigger: DesignSystemMastheadCommandTrigger;
  onOpenCommandPalette: () => void;
  trustStrip: AppShellTrustStripState;
  session: SessionInfo | null;
  /** The signed-in operator. The session's `displayName` is a desk label, not the person. */
  signedInUsername?: string | null;
  actions?: ReactNode;
  provenance?: DataProvenanceKind;
  onRetryLiveData?: () => void;
  retryBusy?: boolean;
  decisionBrief?: AppShellWorkflowContinuityViewModel["decisionBrief"];
  attention?: AppShellAttentionState;
}

/**
 * Dashboard-native workstation masthead. Preserves the operator shell chrome contract:
 * skip-link peer, workspace-navigation trigger, command-palette trigger, trust strip,
 * pluggable actions (activity center, notifications, onboarding), and the session badge -
 * all wired against the design-system masthead token surface.
 */
export function DesignSystemMasthead({
  brandMarkSrc,
  homeRoute = "/",
  workspaceLabel,
  navOpen,
  compactRail = false,
  onToggleRail,
  onOpenNavigation,
  commandTrigger,
  onOpenCommandPalette,
  trustStrip,
  session,
  signedInUsername = null,
  actions,
  provenance = trustStripProvenance(trustStrip),
  onRetryLiveData,
  retryBusy,
  decisionBrief,
  attention
}: DesignSystemMastheadProps) {
  const commandDescriptionId = useId();
  const RailIcon = compactRail ? PanelLeftOpen : PanelLeftClose;
  return (
    <header
      className="workstation-masthead mds-masthead ws-masthead"
      data-design-system-component="Masthead"
      data-provenance={provenance}
      data-environment={trustStrip.environment.variant}
    >
      <div className="workstation-brand-group mds-masthead__brand-group ws-brand">
        {onToggleRail && (
          <button
            type="button"
            className="workstation-rail-toggle"
            aria-label="Compact workspace navigation"
            aria-pressed={compactRail}
            title={compactRail ? "Show workspace pages" : "Show workspaces only"}
            onClick={onToggleRail}
          >
            <RailIcon size={18} aria-hidden="true" />
          </button>
        )}
        <button
          type="button"
          className="workstation-nav-toggle mds-masthead__nav-toggle focus-visible:outline-hidden focus-visible:ring-2 focus-visible:ring-[var(--interaction-focus)]"
          aria-label="Open workspace navigation"
          aria-expanded={navOpen}
          aria-haspopup="dialog"
          onClick={onOpenNavigation}
        >
          <Menu className="h-4 w-4" aria-hidden="true" />
        </button>
        <MastheadHomeLink route={homeRoute}>
          <img src={brandMarkSrc} alt="" aria-hidden="true" />
          <span className="workstation-brand-copy min-w-0">
            <span className="name ws-brand__name">Meridian</span>
          </span>
        </MastheadHomeLink>
        {/* The workspace is named once, visibly, by the header breadcrumb below; the
            masthead only announces it so the banner landmark still states the location. */}
        <span className="sr-only">Current workspace: {workspaceLabel}</span>
      </div>

      <button
        type="button"
        className="workstation-search mds-masthead__search ws-search focus-visible:outline-hidden focus-visible:ring-2 focus-visible:ring-[var(--interaction-focus)]"
        onClick={onOpenCommandPalette}
        aria-label={[commandTrigger.placeholder || commandTrigger.label, commandTrigger.shortcutLabel].filter(Boolean).join(" ")}
        aria-describedby={commandDescriptionId}
        aria-controls={commandTrigger.controlsId}
        aria-expanded={commandTrigger.expanded}
        aria-haspopup={commandTrigger.hasPopup}
      >
        <Search className="h-4 w-4 shrink-0" aria-hidden="true" />
        <span className="workstation-search-placeholder ws-search__txt">{commandTrigger.placeholder}</span>
        <span className="workstation-search-kbd ws-kbd" aria-hidden="true">{commandTrigger.shortcutLabel}</span>
      </button>
      <span id={commandDescriptionId} className="sr-only">
        {commandTrigger.label}. Keyboard shortcut: {commandTrigger.shortcutLabel}.
      </span>

      <DesignSystemTrustStrip
        viewModel={trustStrip}
        provenance={provenance}
        onRetryLiveData={onRetryLiveData}
        retryBusy={retryBusy}
        decisionBrief={decisionBrief}
        attention={attention}
      />

      <div className="workstation-actions mds-masthead__actions">
        {actions}
        {session ? (
          <div
            className="workstation-session-card mds-session-card"
            role="group"
            aria-label={signedInUsername
              ? `Signed in as ${signedInUsername}, ${session.role}, desk ${session.displayName}`
              : `Current session: desk ${session.displayName}, ${session.role}`}
            title={signedInUsername
              ? `${signedInUsername} · ${session.role} · ${session.displayName}`
              : `${session.displayName} · ${session.role}`}
          >
            {/* The environment is the masthead environment badge's leading, never-shrinking
                segment, so the masthead fits one row; the group label still names it. The person
                is the signed-in username; the desk label shows until it loads. */}
            <span className="workstation-session-name">{signedInUsername ?? session.displayName}</span>
            <span className="workstation-session-role text-muted-foreground">{session.role}</span>
          </div>
        ) : (
          <span className="text-xs text-muted-foreground">Loading session...</span>
        )}
      </div>
    </header>
  );
}

const MASTHEAD_HOME_LINK_CLASS =
  "workstation-brand mds-masthead__brand rounded-sm focus-visible:outline-hidden focus-visible:ring-2 focus-visible:ring-[var(--interaction-focus)]";

/** The brand returns to the Daily Control Tower, the workstation's front door. */
function MastheadHomeLink({ route, children }: { route: string; children: ReactNode }) {
  return (
    <Link to={route} className={MASTHEAD_HOME_LINK_CLASS} aria-label="Meridian home, Daily Control Tower">
      {children}
    </Link>
  );
}

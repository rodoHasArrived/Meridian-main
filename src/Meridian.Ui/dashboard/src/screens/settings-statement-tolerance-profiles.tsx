import { useCallback, useEffect, useMemo, useState, type FormEvent } from "react";
import { Scale } from "lucide-react";
import { Badge } from "@/components/ui/badge";
import { Button } from "@/components/ui/button";
import { Card, CardContent, CardDescription, CardHeader, CardTitle } from "@/components/ui/card";
import { Checkbox } from "@/components/ui/checkbox";
import { Input } from "@/components/ui/input";
import { DenseDataTable, type DenseDataTableColumn } from "@/components/meridian/ui-kit-primitives";
import {
  approveStatementToleranceRevision,
  createStatementToleranceProfile,
  getStatementToleranceProfileCatalog,
  previewStatementToleranceProfile,
  reviseStatementToleranceProfile,
  statementToleranceProfileErrorCode,
  withdrawStatementToleranceRevision
} from "@/lib/api/statement-tolerance-profiles.api";
import { useOnGlobalRefresh } from "@/lib/global-refresh";
import {
  defaultEffectiveFrom,
  describeCandidateWindow,
  describeChange,
  describeVarianceCap,
  emptyCashRule,
  emptyPositionRule,
  emptyTransactionRule,
  formatSettlementWindow,
  formFromRules,
  periodsReplacedFrom,
  profileIdProblem,
  rulesFromForm,
  type ToleranceProfileForm,
  type ToleranceRuleListKey
} from "@/screens/settings-statement-tolerance-profiles.form";
import type {
  StatementToleranceImpactPreview,
  StatementToleranceProfile,
  StatementToleranceProfileCatalog,
  StatementTolerancePendingRevision,
  StatementToleranceProfileVersion,
  StatementToleranceRules
} from "@/types/statement-tolerance-profiles";

export const STATEMENT_TOLERANCE_PROFILES_SECTION_ID = "statement-tolerance-profiles";

type EditorMode = { kind: "revise"; profileId: string } | { kind: "create" } | null;

type LoadState =
  | { status: "loading" }
  | { status: "ready"; catalog: StatementToleranceProfileCatalog }
  | { status: "error"; message: string };

const ORIGIN_LABELS: Record<string, string> = {
  BuiltIn: "built in",
  ImportedFromLegacyFile: "imported from tolerance-profiles.json",
  Edited: "edited"
};

function errorMessage(error: unknown, fallback: string): string {
  switch (statementToleranceProfileErrorCode(error)) {
    case "stale_version":
      return "Someone saved a newer version of this profile first. The list now shows it; review it and apply your change again.";
    case "loosening_not_acknowledged":
      return "This change widens what counts as a match. Preview it and confirm the loosening before saving.";
    case "pending_revision_exists":
      return "A loosening of this profile is already waiting for approval. Approve or withdraw it before proposing another change.";
    case "stale_pending_revision":
      return "The loosening waiting for approval changed after you opened it. The list now shows the latest one; review it again.";
    case "self_approval":
      return "You proposed this loosening, so someone else must approve it.";
    case "no_pending_revision":
      return "No loosening is waiting for approval on this profile any more. The list now shows its current state.";
    case "effective_date_in_past":
      return "This date reaches statement periods that have already ended. Confirm that the loosening should apply to them, or choose today or a later date.";
    case "effective_date_before_current_version":
      return "This date is before the current version starts, so it would bring limits approved for later forward. Reload, review the changes shown for that date and confirm them, or choose a later date.";
    default:
      return error instanceof Error && error.message ? error.message : fallback;
  }
}

function changedAt(value: string): string {
  const date = new Date(value);
  return Number.isNaN(date.getTime()) ? value : date.toISOString().slice(0, 16).replace("T", " ") + " UTC";
}

/** Today as yyyy-mm-dd (UTC), the date the host compares an effective-from date with. */
function todayIsoDate(): string {
  return new Date().toISOString().slice(0, 10);
}

function cashSummary(rules: StatementToleranceRules): string {
  return rules.cashRules
    .map(rule => `±${rule.absoluteCashTolerance}${rule.basisPointCashTolerance ? ` or ${rule.basisPointCashTolerance} bps` : ""}, ${formatSettlementWindow(rule.settlementDateToleranceDays)}`)
    .join("; ");
}

/**
 * Settings editor for statement reconciliation tolerance profiles. Every change is previewed, adds a
 * version with a reason, and a loosening must be confirmed; statement runs record the version they used.
 */
export function SettingsStatementToleranceProfilesSection() {
  const [state, setState] = useState<LoadState>({ status: "loading" });
  const [selectedId, setSelectedId] = useState<string | null>(null);
  const [mode, setMode] = useState<EditorMode>(null);
  const [form, setForm] = useState<ToleranceProfileForm | null>(null);
  const [newId, setNewId] = useState("");
  const [reason, setReason] = useState("");
  const [preview, setPreview] = useState<StatementToleranceImpactPreview | null>(null);
  const [confirmLoosening, setConfirmLoosening] = useState(false);
  const [busy, setBusy] = useState(false);
  const [message, setMessage] = useState("");
  const [error, setError] = useState("");
  const [problems, setProblems] = useState<string[]>([]);

  const load = useCallback((signal?: AbortSignal) => {
    return getStatementToleranceProfileCatalog({ signal })
      .then(catalog => {
        if (signal?.aborted) return;
        setState({ status: "ready", catalog });
        setSelectedId(current => current && catalog.profiles.some(profile => profile.profileId === current)
          ? current
          : catalog.defaultProfileId);
      })
      .catch(cause => {
        if (!signal?.aborted) setState({ status: "error", message: errorMessage(cause, "Tolerance profiles could not be loaded.") });
      });
  }, []);

  useEffect(() => {
    const controller = new AbortController();
    void load(controller.signal);
    return () => controller.abort();
  }, [load]);
  useOnGlobalRefresh(() => { void load(); });

  const catalog = state.status === "ready" ? state.catalog : null;
  const selected = useMemo(
    () => catalog?.profiles.find(profile => profile.profileId === selectedId) ?? null,
    [catalog, selectedId]);
  const revised = mode?.kind === "revise" ? catalog?.profiles.find(profile => profile.profileId === mode.profileId) ?? null : null;

  function resetFeedback() {
    setMessage("");
    setError("");
    setProblems([]);
  }

  function editForm(next: ToleranceProfileForm) {
    setForm(next);
    // A preview describes the thresholds it was run for; an edit makes it stale.
    setPreview(null);
    setConfirmLoosening(false);
  }

  function startEditor(nextMode: NonNullable<EditorMode>, rules: StatementToleranceRules) {
    resetFeedback();
    setMode(nextMode);
    setForm(formFromRules(rules));
    setNewId("");
    setReason("");
    setPreview(null);
    setConfirmLoosening(false);
  }

  function cancel() {
    setMode(null);
    setForm(null);
    setPreview(null);
    setProblems([]);
  }

  function parse(): { profileId: string; rules: StatementToleranceRules } | null {
    if (!form || !mode) return null;
    const parsed = rulesFromForm(form);
    const local = parsed.ok === false ? [...parsed.problems] : [];
    const profileId = mode.kind === "create" ? newId.trim().toLowerCase() : mode.profileId;
    if (mode.kind === "create") {
      const idProblem = profileIdProblem(newId, catalog?.profiles.map(profile => profile.profileId) ?? []);
      if (idProblem) local.push(idProblem);
    }
    setProblems(local);
    return parsed.ok && local.length === 0 ? { profileId, rules: parsed.rules } : null;
  }

  async function runPreview() {
    const input = parse();
    if (!input) return;
    setBusy(true);
    setError("");
    try {
      const result = await previewStatementToleranceProfile(input.profileId, { rules: input.rules });
      setPreview(result);
      setConfirmLoosening(false);
      if (result.problems.length > 0) setProblems(result.problems);
    } catch (cause) {
      setError(errorMessage(cause, "The preview could not be produced."));
    } finally {
      setBusy(false);
    }
  }

  async function save(event: FormEvent<HTMLFormElement>) {
    event.preventDefault();
    const input = parse();
    if (!input || !mode) return;
    const local: string[] = [];
    if (!reason.trim()) local.push("Give a reason; it is kept with the version.");
    if (!preview) local.push("Preview the change before saving it.");
    else if (mode.kind === "revise" && preview.changes.length === 0) local.push("Change at least one threshold; a new version must differ from the current one.");
    if (preview?.loosens && !confirmLoosening) local.push("Confirm that this change widens what counts as a match.");
    if (local.length > 0) {
      setProblems(local);
      return;
    }

    setBusy(true);
    setError("");
    setMessage("");
    try {
      if (mode.kind === "create") {
        const created = await createStatementToleranceProfile({ profileId: input.profileId, rules: input.rules, reason: reason.trim() });
        setSelectedId(created.profileId);
        setMessage(`Created ${created.profileId} at version 1. Statement runs and fetch schedules can now name it.`);
      } else if (revised) {
        const updated = await reviseStatementToleranceProfile(revised.profileId, {
          expectedVersion: revised.current.version,
          rules: input.rules,
          reason: reason.trim(),
          acknowledgeLoosening: confirmLoosening
        });
        setMessage(updated.pending
          ? `Version ${updated.pending.proposedVersion} of ${updated.profileId} is waiting for approval; it is not saved as a version yet. Someone other than you must approve it, and runs keep using version ${updated.current.version} until then.`
          : updated.current.effectiveFrom && updated.current.effectiveFrom > todayIsoDate()
            ? `Saved ${updated.profileId} version ${updated.current.version}. It applies to statement periods ending on or after ${updated.current.effectiveFrom}, the date of the version it narrows; earlier periods keep the version in force for them.`
            : `Saved ${updated.profileId} version ${updated.current.version}. The next statement run uses it; earlier runs keep the version they recorded.`);
      }
      cancel();
    } catch (cause) {
      setError(errorMessage(cause, "The profile change was not saved."));
      const code = statementToleranceProfileErrorCode(cause);
      if (code === "stale_version" || code === "pending_revision_exists") cancel();
    } finally {
      setBusy(false);
      await load();
    }
  }

  async function decide(action: () => Promise<StatementToleranceProfile>, success: (updated: StatementToleranceProfile) => string, fallback: string) {
    setBusy(true);
    resetFeedback();
    try {
      setMessage(success(await action()));
    } catch (cause) {
      setError(errorMessage(cause, fallback));
    } finally {
      setBusy(false);
      await load();
    }
  }

  function approve(profile: StatementToleranceProfile, pending: StatementTolerancePendingRevision, decision: ApprovalDecision) {
    return decide(
      () => approveStatementToleranceRevision(profile.profileId, {
        proposedVersion: pending.proposedVersion,
        proposalId: pending.proposalId,
        reason: decision.reason,
        effectiveFrom: decision.effectiveFrom,
        acknowledgeEarlierPeriods: decision.acknowledgeEarlierPeriods
      }),
      updated => `Approved ${updated.profileId} version ${updated.current.version}. It applies to statement periods ending on or after ${updated.current.effectiveFrom ?? decision.effectiveFrom ?? todayIsoDate()}; earlier runs keep the version they recorded.`,
      "The loosening was not approved.");
  }

  function withdraw(profile: StatementToleranceProfile, pending: StatementTolerancePendingRevision, withdrawReason: string) {
    return decide(
      () => withdrawStatementToleranceRevision(profile.profileId, { proposedVersion: pending.proposedVersion, proposalId: pending.proposalId, reason: withdrawReason }),
      updated => `Withdrew proposed version ${pending.proposedVersion} of ${updated.profileId}. Version ${updated.current.version} stays in use.`,
      "The loosening was not withdrawn.");
  }

  const columns: DenseDataTableColumn<StatementToleranceProfile>[] = [
    {
      id: "profile",
      label: "Profile",
      rowHeader: true,
      sortValue: profile => profile.profileId,
      render: profile => (
        <span className="flex flex-wrap items-center gap-1.5">
          <span className="font-mono">{profile.profileId}</span>
          {profile.profileId === catalog?.defaultProfileId ? <Badge variant="default">Used when a run names none</Badge> : null}
          {profile.isBuiltIn ? <Badge variant="outline">Built in</Badge> : null}
          {profile.pending ? <Badge variant="outline">Loosening waiting for approval</Badge> : null}
        </span>
      )
    },
    { id: "version", label: "Version", numeric: true, sortValue: profile => profile.current.version, render: profile => profile.current.version },
    { id: "cash", label: "Cash", render: profile => cashSummary(profile.current.rules) },
    {
      id: "changed",
      label: "Last change",
      render: profile => (
        <span className="text-xs text-muted-foreground">
          {changedAt(profile.current.changedAtUtc)} by {profile.current.changedBy}: {profile.current.reason}
        </span>
      )
    }
  ];

  return (
    <Card id={STATEMENT_TOLERANCE_PROFILES_SECTION_ID} className="scroll-mt-6">
      <CardHeader>
        <CardTitle className="flex items-center gap-2 text-base">
          <Scale className="h-4 w-4 text-primary" aria-hidden="true" />
          Statement tolerance profiles
        </CardTitle>
        <CardDescription>
          How far a broker or custodian statement may differ from Meridian's ledger before a difference becomes a break.
          Each change is previewed and adds a version with a reason; statement runs record the version they were matched with.
        </CardDescription>
      </CardHeader>
      <CardContent className="space-y-4">
        {state.status === "loading" ? <p role="status" className="text-sm text-muted-foreground">Loading tolerance profiles…</p> : null}
        {state.status === "error" ? <p role="alert" className="text-sm text-destructive">{state.message}</p> : null}
        {catalog && catalog.compatibilityNotes.length > 0 ? (
          <section aria-label="Compatibility notes" className="rounded-md border border-warning/40 bg-warning/5 p-3 text-sm">
            <h3 className="font-semibold">From earlier configuration</h3>
            <ul className="mt-1 list-disc space-y-1 pl-5">
              {catalog.compatibilityNotes.map(note => <li key={note}>{note}</li>)}
            </ul>
          </section>
        ) : null}
        {catalog ? (
          <>
            <div className="flex flex-wrap items-center justify-between gap-2">
              <p className="text-sm text-muted-foreground">
                {catalog.profiles.length} {catalog.profiles.length === 1 ? "profile" : "profiles"}. Select one to see its thresholds and history.
              </p>
              <Button type="button" variant="outline" disabled={busy || mode !== null}
                onClick={() => startEditor({ kind: "create" }, (selected ?? catalog.profiles[0]).current.rules)}>
                New profile
              </Button>
            </div>
            <DenseDataTable
              ariaLabel="Statement tolerance profiles"
              caption={null}
              columns={columns}
              rows={catalog.profiles}
              getRowId={profile => profile.profileId}
              getRowAriaLabel={profile => profile.profileId}
              getRowSelectAriaLabel={profile => `Show ${profile.profileId}`}
              onRowSelect={profile => { setSelectedId(profile.profileId); resetFeedback(); }}
              selectedRowId={selectedId}
              emptyText="No profiles."
              maxVisibleRows={null}
              tableClassName="min-w-[40rem]"
            />
          </>
        ) : null}
        {message ? <p role="status" className="text-sm">{message}</p> : null}
        {error ? <p role="alert" className="text-sm text-destructive">{error}</p> : null}
        {problems.length > 0 ? (
          <ul role="alert" aria-label="Fix before saving" className="list-disc space-y-1 pl-5 text-sm text-destructive">
            {problems.map(problem => <li key={problem}>{problem}</li>)}
          </ul>
        ) : null}
        {mode && form ? (
          <form aria-label={mode.kind === "create" ? "New tolerance profile" : `Revise ${mode.profileId}`} onSubmit={save}
            className="space-y-3 rounded-md border border-border/70 p-3">
            <h3 className="text-sm font-semibold">
              {mode.kind === "create" ? "New tolerance profile" : `Revise ${mode.profileId} (now version ${revised?.current.version ?? "?"})`}
            </h3>
            {mode.kind === "create" ? (
              <label className="grid gap-1 text-sm">
                Profile id (what runs and schedules name)
                <Input value={newId} onChange={event => { setNewId(event.target.value); setPreview(null); }} disabled={busy} placeholder="custodian-cash" />
              </label>
            ) : null}
            <RuleEditor form={form} busy={busy} onChange={editForm} />
            <label className="grid gap-1 text-sm">
              Reason for this change
              <Input value={reason} onChange={event => setReason(event.target.value)} disabled={busy} />
            </label>
            {preview ? <ImpactPreview preview={preview} /> : null}
            {preview?.loosens ? (
              <Checkbox checked={confirmLoosening} onCheckedChange={setConfirmLoosening} disabled={busy}
                label="I understand this widens what counts as a match: differences that are breaks today can be matched within tolerance on later runs." />
            ) : null}
            {preview?.loosens && mode.kind === "revise" ? (
              <p className="text-xs text-muted-foreground">
                A loosening is not used until someone other than you approves it. Until then, runs keep using the current version.
              </p>
            ) : null}
            <div className="flex flex-wrap gap-2">
              <Button type="button" variant="secondary" disabled={busy} onClick={() => void runPreview()}>Preview impact</Button>
              <Button type="submit" disabled={busy || !preview}>
                {mode.kind === "create" ? "Create profile" : preview?.loosens ? "Send for approval" : "Save new version"}
              </Button>
              <Button type="button" variant="outline" disabled={busy} onClick={cancel}>Cancel</Button>
            </div>
          </form>
        ) : selected ? (
          <ProfileDetail profile={selected} busy={busy}
            onRevise={() => startEditor({ kind: "revise", profileId: selected.profileId }, selected.current.rules)}
            onApprove={(pending, decision) => void approve(selected, pending, decision)}
            onWithdraw={(pending, withdrawReason) => void withdraw(selected, pending, withdrawReason)} />
        ) : null}
      </CardContent>
    </Card>
  );
}

function RulesTables({ rules, label }: { rules: StatementToleranceRules; label: string }) {
  return (
    <dl aria-label={label} className="grid gap-2 text-sm sm:grid-cols-3">
      <div>
        <dt className="text-muted-foreground">Cash</dt>
        {rules.cashRules.map(rule => (
          <dd key={rule.ruleId}>
            <span className="font-mono text-xs">{rule.ruleId}</span>: ±{rule.absoluteCashTolerance}
            {rule.basisPointCashTolerance ? ` or ${rule.basisPointCashTolerance} bps` : ""}, settles within {formatSettlementWindow(rule.settlementDateToleranceDays)}
          </dd>
        ))}
      </div>
      <div>
        <dt className="text-muted-foreground">Positions</dt>
        {rules.positionRules.map(rule => (
          <dd key={rule.ruleId}>
            <span className="font-mono text-xs">{rule.ruleId}</span>: ±{rule.quantityTolerance} units, ±{rule.marketValueTolerance}
            {rule.basisPointMarketValueTolerance ? ` or ${rule.basisPointMarketValueTolerance} bps (whichever is larger)` : ""} value, ±{rule.priceTolerance} price
          </dd>
        ))}
      </div>
      <div>
        <dt className="text-muted-foreground">Transactions</dt>
        {rules.transactionRules.map(rule => (
          <dd key={rule.ruleId}>
            <span className="font-mono text-xs">{rule.ruleId}</span>: ±{rule.absoluteCashTolerance}, settles within {formatSettlementWindow(rule.settlementDateToleranceDays)}, ±{rule.priceTolerance} price
          </dd>
        ))}
      </div>
      <div className="sm:col-span-3">
        <dt className="text-muted-foreground">Whole profile</dt>
        <dd>Unmatched transactions offered for review within {describeCandidateWindow(rules.candidateDateWindowDays)} of the trade date</dd>
        <dd>Absorbed variance cap per run (base currency): {describeVarianceCap(rules.absorbedVarianceCap)}</dd>
      </div>
    </dl>
  );
}

interface ApprovalDecision {
  reason: string;
  effectiveFrom: string | null;
  acknowledgeEarlierPeriods: boolean;
}

function ProfileDetail({ profile, busy, onRevise, onApprove, onWithdraw }: {
  profile: StatementToleranceProfile;
  busy: boolean;
  onRevise: () => void;
  onApprove: (pending: StatementTolerancePendingRevision, decision: ApprovalDecision) => void;
  onWithdraw: (pending: StatementTolerancePendingRevision, reason: string) => void;
}) {
  const [shownVersion, setShownVersion] = useState<StatementToleranceProfileVersion | null>(null);
  const pending = profile.pending ?? null;
  return (
    <section aria-label={`${profile.profileId} details`} className="space-y-3 rounded-md border border-border/70 p-3">
      <div className="flex flex-wrap items-center justify-between gap-2">
        <h3 className="text-sm font-semibold">{profile.profileId}, version {profile.current.version}</h3>
        <Button type="button" variant="secondary" disabled={busy || pending !== null} onClick={onRevise}>Revise profile</Button>
      </div>
      {pending ? (
        <PendingRevisionPanel key={`${profile.profileId}-${pending.proposalId}`} profileId={profile.profileId} pending={pending} busy={busy}
          onApprove={decision => onApprove(pending, decision)} onWithdraw={reason => onWithdraw(pending, reason)} />
      ) : null}
      <RulesTables rules={profile.current.rules} label={`${profile.profileId} current thresholds`} />
      <div>
        <h4 className="text-xs font-semibold uppercase tracking-wide text-muted-foreground">Version history</h4>
        <ol aria-label={`${profile.profileId} version history`} className="mt-1 space-y-1 text-xs">
          {profile.history.map(version => (
            <li key={version.version} className="flex flex-wrap items-center gap-2">
              <span>
                Version {version.version} ({ORIGIN_LABELS[version.origin] ?? version.origin}): {changedAt(version.changedAtUtc)} by {version.changedBy}. {version.reason}
                {approvalLine(version)}
              </span>
              <Button type="button" size="sm" variant="ghost" onClick={() => setShownVersion(version)}>
                Show thresholds
              </Button>
            </li>
          ))}
        </ol>
      </div>
      {shownVersion ? (
        <div className="rounded-md bg-muted/40 p-2">
          <p className="text-xs text-muted-foreground">
            Version {shownVersion.version}: the thresholds a statement run recording {profile.profileId} v{shownVersion.version} was matched with.
          </p>
          <RulesTables rules={shownVersion.rules} label={`${profile.profileId} version ${shownVersion.version} thresholds`} />
        </div>
      ) : null}
    </section>
  );
}

function approvalLine(version: StatementToleranceProfileVersion): string {
  if (!version.approvedBy) return "";
  const when = version.approvedAtUtc ? ` on ${changedAt(version.approvedAtUtc)}` : "";
  const effective = version.effectiveFrom ? `, effective for periods ending on or after ${version.effectiveFrom}` : "";
  return ` Approved by ${version.approvedBy}${when}${effective}.`;
}

/**
 * A loosening waiting for a second person. Approving makes it the current version from the chosen
 * date; withdrawing drops it. Either needs a reason.
 */
function PendingRevisionPanel({ profileId, pending, busy, onApprove, onWithdraw }: {
  profileId: string;
  pending: StatementTolerancePendingRevision;
  busy: boolean;
  onApprove: (decision: ApprovalDecision) => void;
  onWithdraw: (reason: string) => void;
}) {
  const [reason, setReason] = useState("");
  const [effectiveFrom, setEffectiveFrom] = useState("");
  const [acknowledgeEarlier, setAcknowledgeEarlier] = useState(false);
  const [problem, setProblem] = useState("");
  const today = todayIsoDate();
  const defaultFrom = defaultEffectiveFrom(pending, today);
  const reachesEndedPeriods = effectiveFrom !== "" && effectiveFrom < today;
  const needsConfirmation = effectiveFrom !== "" && effectiveFrom < defaultFrom;
  const replaced = needsConfirmation ? periodsReplacedFrom(pending, effectiveFrom) : [];

  function withReason(next: (trimmed: string) => void) {
    const trimmed = reason.trim();
    if (!trimmed) {
      setProblem("Give a reason; it is kept with the decision.");
      return;
    }
    setProblem("");
    next(trimmed);
  }

  return (
    <section aria-label={`${profileId} loosening waiting for approval`} className="space-y-2 rounded-md border border-warning/40 bg-warning/5 p-3 text-sm">
      <h4 className="font-semibold">Version {pending.proposedVersion} is waiting for approval</h4>
      <p>
        Proposed by {pending.proposedBy} on {changedAt(pending.proposedAtUtc)}, from version {pending.baseVersion}: {pending.reason}
      </p>
      <p className="text-xs text-muted-foreground">Runs keep using the current version until someone other than the proposer approves this. Approve or withdraw it before revising this profile again.</p>
      {pending.changes.length > 0 ? (
        <ul aria-label="Proposed changes" className="list-disc space-y-1 pl-5">
          {pending.changes.map(change => <li key={`${change.category}-${change.ruleId}-${change.setting}`}>{describeChange(change)}</li>)}
        </ul>
      ) : null}
      {!needsConfirmation && pending.inForceVersion != null && (pending.changesFromInForce?.length ?? 0) > 0 ? (
        <>
          <p className="text-xs">
            Version {pending.inForceVersion} is in force today and stays in force until {defaultFrom} unless you choose an earlier date. If approved from today, today's limits change from version {pending.inForceVersion}:
          </p>
          <ul aria-label="Changes from the version in force today" className="list-disc space-y-1 pl-5">
            {pending.changesFromInForce!.map(change => <li key={`in-force-${change.category}-${change.ruleId}-${change.setting}`}>{describeChange(change)}</li>)}
          </ul>
        </>
      ) : null}
      <label className="grid gap-1">
        Reason for approving or withdrawing
        <Input value={reason} onChange={event => setReason(event.target.value)} disabled={busy} />
      </label>
      <label className="grid gap-1">
        Effective for periods ending on or after (blank for {defaultFrom > today ? `${defaultFrom}, when version ${pending.baseVersion} starts` : "today"})
        <Input type="date" value={effectiveFrom} disabled={busy}
          onChange={event => { setEffectiveFrom(event.target.value); setAcknowledgeEarlier(false); }} />
      </label>
      {needsConfirmation ? (
        <>
          {replaced.map(period => (
            <div key={period.version}>
              <p className="text-xs">
                {period.from != null && period.from > effectiveFrom
                  ? `Version ${period.version} is in force from ${period.from}. It would change too:`
                  : `Version ${period.version} is in force on ${effectiveFrom}. From that date it would change:`}
              </p>
              <ul aria-label={`Changes from version ${period.version}`} className="list-disc space-y-1 pl-5">
                {period.changes.length === 0 ? <li>No threshold changes.</li> : null}
                {period.changes.map(change => <li key={`${change.category}-${change.ruleId}-${change.setting}`}>{describeChange(change)}</li>)}
              </ul>
            </div>
          ))}
          <Checkbox checked={acknowledgeEarlier} onCheckedChange={setAcknowledgeEarlier} disabled={busy}
            label={reachesEndedPeriods
              ? "Apply to statement periods that have already ended"
              : `Apply these limits before ${defaultFrom}, when version ${pending.baseVersion} starts`} />
        </>
      ) : null}
      {problem ? <p role="alert" className="text-destructive">{problem}</p> : null}
      <div className="flex flex-wrap gap-2">
        <Button type="button" disabled={busy || (needsConfirmation && !acknowledgeEarlier)}
          onClick={() => withReason(trimmed => onApprove({
            reason: trimmed,
            effectiveFrom: effectiveFrom || null,
            acknowledgeEarlierPeriods: needsConfirmation && acknowledgeEarlier
          }))}>
          Approve loosening
        </Button>
        <Button type="button" variant="outline" disabled={busy} onClick={() => withReason(onWithdraw)}>Withdraw loosening</Button>
      </div>
    </section>
  );
}

function RuleEditor({ form, busy, onChange }: { form: ToleranceProfileForm; busy: boolean; onChange: (form: ToleranceProfileForm) => void }) {
  function update<K extends ToleranceRuleListKey>(key: K, index: number, field: string, value: string) {
    const rows = form[key].map((row, rowIndex) => rowIndex === index ? { ...row, [field]: value } : row);
    onChange({ ...form, [key]: rows });
  }
  function remove<K extends ToleranceRuleListKey>(key: K, index: number) {
    onChange({ ...form, [key]: form[key].filter((_, rowIndex) => rowIndex !== index) });
  }
  const input = (key: ToleranceRuleListKey, index: number, field: string, label: string, value: string) => (
    <label className="grid gap-1 text-xs">
      {label}
      <Input value={value} disabled={busy} inputMode={field === "window" || field === "ruleId" ? "text" : "decimal"}
        onChange={event => update(key, index, field, event.target.value)} />
    </label>
  );
  const removeButton = (key: ToleranceRuleListKey, index: number, ruleId: string) => (
    <Button type="button" size="sm" variant="ghost" disabled={busy} onClick={() => remove(key, index)} aria-label={`Remove rule ${ruleId}`}>
      Remove
    </Button>
  );

  return (
    <div className="space-y-3">
      <fieldset className="space-y-2">
        <legend className="text-sm font-medium">Cash rules (amounts in the run's currency; settlement window as 5m, 2h or 1d)</legend>
        {form.cash.map((rule, index) => (
          <div key={index} className="grid items-end gap-2 sm:grid-cols-5">
            {input("cash", index, "ruleId", "Rule id", rule.ruleId)}
            {input("cash", index, "absolute", "Amount", rule.absolute)}
            {input("cash", index, "basisPoints", "Basis points (blank for none)", rule.basisPoints)}
            {input("cash", index, "window", "Settlement window", rule.window)}
            {removeButton("cash", index, rule.ruleId)}
          </div>
        ))}
        <Button type="button" size="sm" variant="outline" disabled={busy}
          onClick={() => onChange({ ...form, cash: [...form.cash, emptyCashRule(form.cash.length + 1)] })}>Add cash rule</Button>
      </fieldset>
      <fieldset className="space-y-2">
        <legend className="text-sm font-medium">Position rules (quantity in units, market value in the run's currency, price per unit)</legend>
        {form.position.map((rule, index) => (
          <div key={index} className="grid items-end gap-2 sm:grid-cols-6">
            {input("position", index, "ruleId", "Rule id", rule.ruleId)}
            {input("position", index, "quantity", "Quantity", rule.quantity)}
            {input("position", index, "marketValue", "Market value", rule.marketValue)}
            {input("position", index, "valueBasisPoints", "Value basis points (blank for none)", rule.valueBasisPoints)}
            {input("position", index, "price", "Price", rule.price)}
            {removeButton("position", index, rule.ruleId)}
          </div>
        ))}
        <Button type="button" size="sm" variant="outline" disabled={busy}
          onClick={() => onChange({ ...form, position: [...form.position, emptyPositionRule(form.position.length + 1)] })}>Add position rule</Button>
      </fieldset>
      <fieldset className="space-y-2">
        <legend className="text-sm font-medium">Transaction rules (amount in the run's currency, price per unit)</legend>
        {form.transaction.map((rule, index) => (
          <div key={index} className="grid items-end gap-2 sm:grid-cols-5">
            {input("transaction", index, "ruleId", "Rule id", rule.ruleId)}
            {input("transaction", index, "amount", "Amount", rule.amount)}
            {input("transaction", index, "window", "Settlement window", rule.window)}
            {input("transaction", index, "price", "Price", rule.price)}
            {removeButton("transaction", index, rule.ruleId)}
          </div>
        ))}
        <Button type="button" size="sm" variant="outline" disabled={busy}
          onClick={() => onChange({ ...form, transaction: [...form.transaction, emptyTransactionRule(form.transaction.length + 1)] })}>Add transaction rule</Button>
      </fieldset>
      <fieldset className="space-y-2">
        <legend className="text-sm font-medium">Whole profile</legend>
        <div className="grid items-end gap-2 sm:grid-cols-2">
          <label className="grid gap-1 text-xs">
            Candidate date window (business days, 0 to 31; blank for 2)
            <Input value={form.candidateDateWindowDays} disabled={busy} inputMode="numeric"
              onChange={event => onChange({ ...form, candidateDateWindowDays: event.target.value })} />
          </label>
          <label className="grid gap-1 text-xs">
            Absorbed variance cap per run (base currency; blank for no limit)
            <Input value={form.absorbedVarianceCap} disabled={busy} inputMode="decimal"
              onChange={event => onChange({ ...form, absorbedVarianceCap: event.target.value })} />
          </label>
        </div>
        <p className="text-xs text-muted-foreground">
          The window decides how far either side of a trade date an unmatched transaction is still offered for review. The cap is the
          most one run may accept inside tolerance in total; beyond it the run raises one review break. Rule amounts are in US dollars for
          broker and custodian runs, and in the account's own currency for a bank-statement run. The cap stays in base currency: a bank
          run's total is converted first, or sent to review when no dated exchange rate is available.
        </p>
      </fieldset>
    </div>
  );
}

function ImpactPreview({ preview }: { preview: StatementToleranceImpactPreview }) {
  return (
    <section aria-label="Impact preview" className="space-y-2 rounded-md border border-border/70 bg-muted/30 p-3 text-sm">
      <h4 className="font-semibold">
        {preview.isNewProfile ? `Creates ${preview.profileId} at version 1` : `Adds version ${preview.proposedVersion} of ${preview.profileId}`}
        {preview.loosens ? <Badge variant="outline" className="ml-2">Loosens matching</Badge> : null}
      </h4>
      {preview.changes.length === 0 && !preview.isNewProfile ? <p>No threshold changes.</p> : null}
      {!preview.isNewProfile && preview.changes.length > 0 ? (
        <ul aria-label="Threshold changes" className="list-disc space-y-1 pl-5">
          {preview.changes.map(change => <li key={`${change.category}-${change.ruleId}-${change.setting}`}>{describeChange(change)}</li>)}
        </ul>
      ) : null}
      <ul aria-label="What saving reaches" className="list-disc space-y-1 pl-5">
        {preview.consequences.map(line => <li key={line}>{line}</li>)}
      </ul>
      {preview.affectedScheduleIds.length > 0 ? (
        <p className="text-xs">Fetch schedules: <span className="font-mono">{preview.affectedScheduleIds.join(", ")}</span></p>
      ) : null}
      <div>
        <h5 className="text-xs font-semibold uppercase tracking-wide text-muted-foreground">Not established by this preview</h5>
        <ul aria-label="Not established" className="list-disc space-y-1 pl-5 text-xs text-muted-foreground">
          {preview.notEstablished.map(line => <li key={line}>{line}</li>)}
        </ul>
      </div>
    </section>
  );
}

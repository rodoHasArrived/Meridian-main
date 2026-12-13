/**
 * Research working sets panel for Data → Storage assurance.
 *
 * A working set is a sealed, hash-identified selection of market data already stored on this host.
 * A research backtest can read one without a provider or network connection, and a rerun later reads
 * the same bytes or is refused. Before this panel, sealing, verifying and retiring were API-only.
 *
 * The host stays the authority: it hashes the files, decides integrity and keeps retired manifests as
 * evidence. Nothing here copies, exports or deletes market data, and no action is queued or retried
 * automatically. Usage rights are shown as not established because Meridian does not record the
 * provider's licensing terms.
 */

import { useCallback, useEffect, useMemo, useState } from "react";
import { Snowflake } from "lucide-react";
import { Badge } from "@/components/ui/badge";
import { Button } from "@/components/ui/button";
import { CardContent, CardDescription, CardHeader, CardTitle } from "@/components/ui/card";
import { Input } from "@/components/ui/input";
import { PanelReload } from "@/components/ui/panel-reload";
import { StatusBanner } from "@/components/ui/status-banner";
import { ApiError } from "@/lib/api-errors";
import { formatTimestamp as formatDisplayTimestamp } from "@/lib/format";
import {
  getResearchWorkingSets,
  retireResearchWorkingSet,
  sealResearchWorkingSet,
  verifyResearchWorkingSet
} from "@/lib/api/research-working-sets.api";
import { formatBytes } from "@/screens/data-operations-maintenance.view-model";
import {
  EMPTY_SEAL_FORM,
  USAGE_RIGHTS_NOTICE,
  buildRetireReason,
  buildSealRequest,
  describeCoverage,
  describeStatus,
  describeUsageRights,
  describeVerification,
  shortIdentity,
  sortWorkingSets,
  utcToday,
  type SealFormInput
} from "@/screens/data-operations-research-working-sets.view-model";
import type {
  ResearchWorkingSetListing,
  ResearchWorkingSetSummary,
  ResearchWorkingSetVerification
} from "@/types/research-working-sets.types";

type ListState =
  | { kind: "loading" }
  | { kind: "ready"; value: ResearchWorkingSetListing }
  | { kind: "unavailable"; message: string }
  | { kind: "failed"; message: string };

export function ResearchWorkingSetsPanel({ today = utcToday }: { today?: () => string } = {}) {
  const [listing, setListing] = useState<ListState>({ kind: "loading" });
  const [form, setForm] = useState<SealFormInput>(EMPTY_SEAL_FORM);
  const [formError, setFormError] = useState<string | null>(null);
  const [busy, setBusy] = useState<string | null>(null);
  const [actionError, setActionError] = useState<string | null>(null);
  const [notice, setNotice] = useState<string | null>(null);
  const [verifications, setVerifications] = useState<Record<string, ResearchWorkingSetVerification>>({});
  const [retiring, setRetiring] = useState<{ workingSetId: string; reason: string } | null>(null);
  const [showRetired, setShowRetired] = useState(false);

  const refresh = useCallback(async () => {
    try {
      setListing({ kind: "ready", value: await getResearchWorkingSets() });
    } catch (reason) {
      setListing(toListState(reason));
    }
  }, []);

  useEffect(() => { void refresh(); }, [refresh]);

  const sets = useMemo(() => (listing.kind === "ready" ? sortWorkingSets(listing.value.workingSets) : []), [listing]);
  const active = sets.filter((set) => set.isActive);
  const retired = sets.filter((set) => !set.isActive);
  const preview = buildSealRequest(form, today());

  async function seal() {
    const built = buildSealRequest(form, today());
    if ("error" in built) {
      setFormError(built.error);
      return;
    }
    setFormError(null);
    setActionError(null);
    setNotice(null);
    setBusy("seal");
    try {
      const manifest = await sealResearchWorkingSet(built.request);
      setForm(EMPTY_SEAL_FORM);
      setNotice(
        `Sealed "${manifest.name}" (${manifest.workingSetId}): ${manifest.entries.length} partitions, dataset ${shortIdentity(manifest.datasetIdentity)}. ` +
        "Retention keeps its data until it is retired."
      );
      await refresh();
    } catch (reason) {
      setActionError(actionMessage(reason, "seal"));
    } finally {
      setBusy(null);
    }
  }

  async function verify(set: ResearchWorkingSetSummary) {
    setActionError(null);
    setBusy(`verify:${set.workingSetId}`);
    try {
      const verification = await verifyResearchWorkingSet(set.workingSetId);
      setVerifications((current) => ({ ...current, [set.workingSetId]: verification }));
    } catch (reason) {
      setActionError(actionMessage(reason, "verify"));
    } finally {
      setBusy(null);
    }
  }

  async function retire() {
    if (!retiring) return;
    const built = buildRetireReason(retiring.reason);
    if ("error" in built) {
      setActionError(built.error);
      return;
    }
    setActionError(null);
    setNotice(null);
    setBusy(`retire:${retiring.workingSetId}`);
    try {
      const manifest = await retireResearchWorkingSet(retiring.workingSetId, built.reason);
      setRetiring(null);
      setNotice(`Retired "${manifest.name}". Its manifest is kept as evidence; its data is subject to retention again and backtests can no longer read it.`);
      await refresh();
    } catch (reason) {
      setActionError(actionMessage(reason, "retire"));
      if (reason instanceof ApiError && reason.status === 404) {
        setRetiring(null);
        await refresh();
      }
    } finally {
      setBusy(null);
    }
  }

  return (
    <section aria-labelledby="research-working-sets-title" id="research-working-sets" className="workspace-region space-y-3">
      <CardHeader>
        <div className="flex flex-wrap items-start justify-between gap-3">
          <div>
            <CardTitle id="research-working-sets-title">Research working sets</CardTitle>
            <CardDescription>
              Frozen, hash-identified copies of the market data already stored on this host. A Strategy Builder backtest can read one
              without a provider or network connection, and a rerun reads the same bytes or is refused. Sealing and verifying read stored
              files only; nothing is downloaded, copied or exported.
            </CardDescription>
          </div>
          <PanelReload reload={refresh} failed={listing.kind === "failed"} what="research working sets" />
        </div>
      </CardHeader>
      <CardContent className="space-y-4">
        {actionError ? <StatusBanner tone="danger" title="Working-set action not applied" detail={actionError} /> : null}
        {notice ? <StatusBanner tone="success" title="Working sets updated" detail={notice} /> : null}
        {listing.kind === "unavailable" ? <StatusBanner tone="warning" title="Working sets unavailable" detail={listing.message} /> : null}
        {listing.kind === "failed" ? <StatusBanner tone="danger" title="Working sets could not be read" detail={listing.message} /> : null}
        {listing.kind === "ready" && !listing.value.complete ? (
          <StatusBanner
            tone="warning"
            title="Some working-set manifests could not be read"
            detail={listing.value.problems.map((problem) => `${problem.fileName}: ${problem.problem}`).join(" ")}
          />
        ) : null}
        <p className="text-xs text-muted-foreground" data-testid="working-set-usage-rights">{USAGE_RIGHTS_NOTICE}</p>

        <form
          className="grid gap-2 rounded-[2px] border border-border p-3 md:grid-cols-6"
          aria-label="Seal a research working set"
          onSubmit={(event) => { event.preventDefault(); void seal(); }}
        >
          <label className="flex flex-col gap-1 text-xs font-medium md:col-span-2">
            Name
            <Input value={form.name} onChange={(event) => setForm({ ...form, name: event.target.value })} placeholder="large-cap-h1-2024" />
          </label>
          <label className="flex flex-col gap-1 text-xs font-medium md:col-span-2">
            Symbols
            <Input value={form.symbols} onChange={(event) => setForm({ ...form, symbols: event.target.value })} placeholder="AAPL, MSFT" />
          </label>
          <label className="flex flex-col gap-1 text-xs font-medium">
            From
            <Input type="date" value={form.from} onChange={(event) => setForm({ ...form, from: event.target.value })} />
          </label>
          <label className="flex flex-col gap-1 text-xs font-medium">
            To
            <Input type="date" value={form.to} onChange={(event) => setForm({ ...form, to: event.target.value })} />
          </label>
          <label className="flex flex-col gap-1 text-xs font-medium md:col-span-6">
            Purpose (optional)
            <Input value={form.purpose} onChange={(event) => setForm({ ...form, purpose: event.target.value })} placeholder="Momentum study baseline" />
          </label>
          <div className="flex flex-wrap items-center gap-2 md:col-span-6">
            <Button type="submit" size="sm" disabled={busy === "seal"} disabledReason="The working set is being sealed.">
              <Snowflake className="mr-2 h-4 w-4" aria-hidden="true" />
              {busy === "seal" ? "Sealing…" : "Seal working set"}
            </Button>
            <span className="text-xs text-muted-foreground">
              {"error" in preview
                ? preview.error
                : `Seals every stored event type for ${preview.request.symbols.length} symbol${preview.request.symbols.length === 1 ? "" : "s"}, ${preview.request.from} to ${preview.request.to}.`}
            </span>
          </div>
          {formError ? <div role="alert" className="text-xs text-danger md:col-span-6">{formError}</div> : null}
        </form>

        {listing.kind === "ready" && active.length === 0 ? (
          <p className="text-xs text-muted-foreground">No active working sets. Backtests read the live data root, which can change between runs.</p>
        ) : null}
        <ul className="space-y-2" aria-label="Active research working sets">
          {active.map((set) => (
            <WorkingSetItem
              key={set.workingSetId}
              set={set}
              verification={verifications[set.workingSetId] ?? null}
              busy={busy}
              retiring={retiring?.workingSetId === set.workingSetId ? retiring.reason : null}
              onVerify={() => void verify(set)}
              onStartRetire={() => { setActionError(null); setRetiring({ workingSetId: set.workingSetId, reason: "" }); }}
              onRetireReasonChange={(reason) => setRetiring({ workingSetId: set.workingSetId, reason })}
              onRetire={() => void retire()}
              onCancelRetire={() => setRetiring(null)}
            />
          ))}
        </ul>
        {retired.length > 0 ? (
          <div className="space-y-2">
            <Button type="button" size="sm" variant="outline" aria-expanded={showRetired} onClick={() => setShowRetired((value) => !value)}>
              {showRetired ? "Hide retired working sets" : `Show ${retired.length} retired working set${retired.length === 1 ? "" : "s"}`}
            </Button>
            {showRetired ? (
              <ul className="space-y-2" aria-label="Retired research working sets">
                {retired.map((set) => (
                  <li key={set.workingSetId} className="rounded-[2px] border border-border bg-secondary/20 p-3 text-xs text-muted-foreground">
                    <div className="font-medium text-foreground">{set.name}</div>
                    <div>{set.symbols.join(", ")} · {set.from} to {set.to} · dataset <code title={set.datasetIdentity}>{shortIdentity(set.datasetIdentity)}</code></div>
                    <div>Retired {set.retiredAtUtc ? formatTimestamp(set.retiredAtUtc) : ""} · {set.retireReason ?? "no reason recorded"}</div>
                  </li>
                ))}
              </ul>
            ) : null}
          </div>
        ) : null}
      </CardContent>
    </section>
  );
}

function WorkingSetItem({
  set, verification, busy, retiring, onVerify, onStartRetire, onRetireReasonChange, onRetire, onCancelRetire
}: {
  set: ResearchWorkingSetSummary;
  verification: ResearchWorkingSetVerification | null;
  busy: string | null;
  retiring: string | null;
  onVerify: () => void;
  onStartRetire: () => void;
  onRetireReasonChange: (reason: string) => void;
  onRetire: () => void;
  onCancelRetire: () => void;
}) {
  const coverage = describeCoverage(set);
  const status = describeStatus(set);
  const verified = verification ? describeVerification(verification) : null;
  const verifying = busy === `verify:${set.workingSetId}`;
  return (
    <li className="rounded-[2px] border border-border p-3 text-sm" aria-label={`Working set ${set.name}`}>
      <div className="flex flex-wrap items-start justify-between gap-2">
        <div className="min-w-0 space-y-0.5">
          <div className="flex flex-wrap items-center gap-2">
            <span className="font-medium">{set.name}</span>
            <Badge variant={status.tone}>{status.label}</Badge>
            <Badge variant={coverage.tone}>{coverage.text}</Badge>
          </div>
          {set.purpose ? <div className="text-xs text-muted-foreground">{set.purpose}</div> : null}
          <div className="text-xs text-muted-foreground">
            {set.symbols.join(", ")} · {set.from} to {set.to}
            {set.eventTypes.length > 0 ? ` · ${set.eventTypes.join(", ")} only` : " · every stored event type"}
          </div>
          <div className="text-xs text-muted-foreground">
            {set.partitionCount} partitions · {formatBytes(set.totalBytes)} · sources {set.sources.length > 0 ? set.sources.join(", ") : "not recorded"} · usage rights {describeUsageRights(set.usageRights)}
          </div>
          <div className="text-xs text-muted-foreground">
            <code className="font-mono" title={`Working set id ${set.workingSetId}`}>{set.workingSetId}</code> · dataset{" "}
            <code className="font-mono" title={set.datasetIdentity}>{shortIdentity(set.datasetIdentity)}</code> · sealed by {set.sealedBy} · {formatTimestamp(set.sealedAtUtc)}
          </div>
        </div>
        <div className="flex flex-wrap gap-2">
          <Button type="button" size="sm" variant="outline" disabled={verifying} disabledReason="The working set is being verified." onClick={onVerify}>
            {verifying ? "Verifying…" : "Verify"}
          </Button>
          {retiring === null ? (
            <Button type="button" size="sm" variant="outline" onClick={onStartRetire}>Retire…</Button>
          ) : null}
        </div>
      </div>
      {verified && verification ? (
        <div className="mt-2" data-testid={`working-set-verification-${set.workingSetId}`}>
          <StatusBanner
            tone={verified.tone === "default" ? "info" : verified.tone}
            title={verified.title}
            detail={`${verified.detail} Checked ${formatTimestamp(verification.verifiedAtUtc)}.`}
          />
        </div>
      ) : null}
      {retiring !== null ? (
        <div className="mt-2 flex flex-wrap items-end gap-2">
          <label className="flex flex-1 flex-col gap-1 text-xs font-medium">
            Retire reason
            <Input value={retiring} onChange={(event) => onRetireReasonChange(event.target.value)} />
          </label>
          <Button
            type="button"
            size="sm"
            variant="destructive"
            disabled={!retiring.trim() || busy === `retire:${set.workingSetId}`}
            disabledReason={!retiring.trim() ? "Give a reason for retiring the working set." : "The working set is being retired."}
            onClick={onRetire}
          >
            Retire working set
          </Button>
          <Button type="button" size="sm" variant="outline" onClick={onCancelRetire}>Keep it</Button>
        </div>
      ) : null}
    </li>
  );
}

function toListState(reason: unknown): ListState {
  if (reason instanceof ApiError && reason.status === 503) {
    return { kind: "unavailable", message: "Research working sets are not registered on this host, or their manifests cannot be listed." };
  }
  if (reason instanceof ApiError && reason.status === 403) {
    return { kind: "failed", message: "Viewing working sets needs the View historical data, View strategies or Manage storage permission." };
  }
  return { kind: "failed", message: reason instanceof Error ? reason.message : "The read could not be completed." };
}

function actionMessage(reason: unknown, action: "seal" | "verify" | "retire"): string {
  if (reason instanceof ApiError) {
    if (reason.status === 403) {
      return action === "verify"
        ? "You cannot verify working sets: it needs the View historical data, View strategies or Manage storage permission."
        : `You cannot ${action} working sets: it needs the Manage storage permission and a signed-in operator.`;
    }
    if (reason.status === 404) return "The host has no working set with that id. The list has been reloaded.";
    if (reason.status === 503) return "Research working sets are not registered on this host.";
    if (reason.status === 409 && action === "seal") return `Nothing was sealed. ${reason.message}`;
  }
  return reason instanceof Error ? reason.message : `The working set could not be ${action === "seal" ? "sealed" : `${action}d`}.`;
}

function formatTimestamp(value: string): string {
  return formatDisplayTimestamp(new Date(value));
}

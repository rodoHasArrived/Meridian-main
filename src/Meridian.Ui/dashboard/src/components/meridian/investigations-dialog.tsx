import { useCallback, useEffect, useId, useRef, useState } from "react";
import { Link } from "react-router-dom";
import { InvestigationFigures } from "@/components/meridian/investigation-figures";
import { Button } from "@/components/ui/button";
import { Dialog, DialogCloseButton, DialogContent, DialogDescription, DialogHeader, DialogTitle } from "@/components/ui/dialog";
import { Input } from "@/components/ui/input";
import { TextArea } from "@/components/ui/text-area";
import { INVESTIGATION_NOTES_MAX, INVESTIGATION_QUESTION_MAX } from "@/lib/investigations";
import { useInvestigationsList, type InvestigationOutcome, type InvestigationsSource } from "@/lib/investigations-source";
import { formatCompactTimestamp } from "@/lib/format";
import type { InvestigationPageFreshness } from "@/types/investigations";

interface InvestigationsDialogProps {
  open: boolean;
  onOpenChange: (open: boolean) => void;
  /** The page the operator is on, offered as the next page to add. Null on pages without a name. */
  currentPage: { route: string; label: string } | null;
  source: InvestigationsSource;
}

function formatInvestigationTimestamp(value: string): string {
  return Number.isNaN(Date.parse(value)) ? "at an unknown time" : formatCompactTimestamp(value);
}

const FRESHNESS_LABELS: Record<string, string> = {
  Unchanged: "Unchanged",
  Changed: "Changed since added",
  NoLongerAvailable: "No longer available",
  NotCheckable: "Not tracked",
  Unavailable: "Could not check"
};

function freshnessLabel(freshness: InvestigationPageFreshness) {
  return FRESHNESS_LABELS[freshness.status] ?? freshness.status;
}

/**
 * What the last check found. A page or figure that is not tracked, could not be read or was not covered
 * was not checked, and must not read as unchanged. The desktop's InvestigationPresentation.Summarize
 * says the same for pages.
 */
function describeFindings(statuses: (string | undefined)[], one: "page" | "figure"): string {
  const many = `${one}s`;
  const attention = statuses.filter((status) => status === "Changed" || status === "NoLongerAvailable").length;
  const unchanged = statuses.filter((status) => status === "Unchanged").length;
  const notChecked = statuses.length - attention - unchanged;
  const notCheckedText = `${notChecked} ${notChecked === 1 ? `${one} was` : `${many} were`} not checked`;
  if (attention > 0) {
    return `${attention} ${attention === 1 ? `${one} needs` : `${many} need`} a second look${notChecked > 0 ? `; ${notCheckedText}` : ""}`;
  }
  if (notChecked === 0) return one === "page" ? "No page's record has changed" : "No figure has changed";
  return unchanged === 0
    ? `${notCheckedText}, so whether anything changed is not known`
    : `No change in the ${unchanged} ${unchanged === 1 ? one : many} checked; ${notCheckedText}`;
}

function FreshnessNote({ freshness }: { freshness: InvestigationPageFreshness | undefined }) {
  if (!freshness) return null;
  const emphasis = freshness.status === "Changed" || freshness.status === "NoLongerAvailable";
  return (
    <span className="block text-xs" data-freshness={freshness.status}>
      <span className={emphasis ? "font-semibold text-foreground" : "text-muted-foreground"}>{freshnessLabel(freshness)}</span>
      <span className="text-muted-foreground"> · {freshness.detail}</span>
    </span>
  );
}

/**
 * Lists the operator's investigations and the pages gathered for the active one. An entry reopens a
 * page; it never copies or changes a record. On a host that keeps investigations, each page also says
 * whether the record it shows changed after it was added, and each kept figure what it was and is now.
 */
export function InvestigationsDialog({ open, onOpenChange, currentPage, source }: InvestigationsDialogProps) {
  const { checkFreshness, mode, owner, saveNotes } = source;
  const list = useInvestigationsList(source);
  const { active } = list;
  const titleId = useId();
  const helpId = useId();
  const [question, setQuestion] = useState("");
  // Host notes are edited here and saved shortly after typing stops, and again whenever the dialog
  // closes or unmounts, so Escape or a click outside never drops them. Text stays pending until the
  // host accepts it, so a refused save is sent again later. Browser notes save as typed.
  const [draft, setDraft] = useState<{ id: string; notes: string } | null>(null);
  const pendingNotes = useRef(new Map<string, string>());
  const saveTimer = useRef<number | null>(null);
  const [message, setMessage] = useState<string | null>(null);
  const [armedDelete, setArmedDelete] = useState<string | null>(null);
  const [busy, setBusy] = useState(false);

  const flushNotes = useCallback(() => {
    if (saveTimer.current !== null) {
      window.clearTimeout(saveTimer.current);
      saveTimer.current = null;
    }
    const pending = pendingNotes.current;
    for (const [id, text] of pending) {
      void saveNotes(id, text).then((outcome) => {
        // Text typed while this save ran is still pending, and so is text the host refused.
        if (pending.get(id) !== text) return;
        if (outcome.ok) pending.delete(id);
        else setMessage(`${outcome.message} Your notes are not saved yet. They are kept here and sent again when you edit them or reopen this dialog.`);
      });
    }
  }, [saveNotes]);

  const draftId = active?.id ?? null;
  useEffect(() => {
    setArmedDelete(null);
    flushNotes();
    const unsaved = draftId === null ? undefined : pendingNotes.current.get(draftId);
    setDraft(draftId !== null && unsaved !== undefined ? { id: draftId, notes: unsaved } : null);
  }, [draftId, flushNotes]);

  useEffect(() => {
    // Opening sends again whatever an earlier save could not store.
    flushNotes();
    if (!open) {
      setQuestion("");
      setMessage(null);
      setArmedDelete(null);
    }
  }, [open, flushNotes]);

  useEffect(() => flushNotes, [flushNotes]);

  // Notes the host has not accepted belong to the operator who typed them. This runs
  // after the flush above, so unmounting still sends them.
  useEffect(() => () => {
    pendingNotes.current = new Map();
    setDraft(null);
  }, [owner]);

  const notes = draft && active && draft.id === active.id ? draft.notes : active?.notes ?? "";
  const editNotes = (value: string) => {
    if (!active) return;
    if (active.revision === null) {
      void saveNotes(active.id, value);
      return;
    }
    setDraft({ id: active.id, notes: value });
    pendingNotes.current.set(active.id, value);
    if (saveTimer.current !== null) window.clearTimeout(saveTimer.current);
    saveTimer.current = window.setTimeout(flushNotes, 600);
  };

  // Check the active investigation's pages when it is shown, and again after each change on the host.
  const activeId = active?.id ?? null;
  const activeRevision = active?.revision ?? null;
  useEffect(() => {
    if (open && mode === "host" && activeId && activeRevision !== null) void checkFreshness();
  }, [open, mode, activeId, activeRevision, checkFreshness]);

  const run = async (action: () => Promise<InvestigationOutcome>, after?: (outcome: InvestigationOutcome) => void) => {
    setBusy(true);
    try {
      const outcome = await action();
      if (outcome.message) setMessage(outcome.message);
      after?.(outcome);
    } finally {
      setBusy(false);
    }
  };

  // Until the host answers, it is not known where a new investigation would be kept.
  const startDisabled = busy || mode === "loading";
  const start = () => {
    if (startDisabled) return;
    void run(() => source.start(question, currentPage), (outcome) => {
      if (outcome.ok) setQuestion("");
    });
  };
  const closeInvestigation = (id: string) => {
    // Deleting the investigation deletes its notes, unless the host refuses.
    const unsaved = pendingNotes.current.get(id);
    pendingNotes.current.delete(id);
    void run(() => source.close(id), (outcome) => {
      if (!outcome.ok && unsaved !== undefined) pendingNotes.current.set(id, unsaved);
    });
  };
  const close = () => onOpenChange(false);
  const pagePresent = Boolean(currentPage && active?.pages.some((page) => page.route === currentPage.route));
  const freshness = source.freshness && active && source.freshness.investigationId === active.id ? source.freshness : null;
  const freshnessByRoute = new Map((freshness?.pages ?? []).map((page) => [page.route, page]));

  const localReason = source.signInRequired
    ? "no one is signed in."
    : "this host does not keep investigations.";
  const storageText = mode === "host"
    ? "Saved on this host for you only. The desktop workstation and read-only assistant tools can read them."
    : mode === "loading"
      ? "Checking where investigations are kept…"
      : owner === null
        ? "You are not signed in, so these are not saved and last only until this page reloads."
        : list.unsaved
          ? `For you only, in this browser, because ${localReason}`
          : `Saved in this browser for you only, because ${localReason}`;

  const findings = active && freshness ? [
    active.pages.length ? describeFindings(active.pages.map((page) => freshnessByRoute.get(page.route)?.status), "page") : null,
    active.figures.length
      ? describeFindings(active.figures.map((figure) => freshness.figures?.find((item) => item.figureId === figure.figureId)?.status), "figure")
      : null
  ].filter((text) => text !== null).join(". ") : "";
  const freshnessSummary = source.freshnessError
    ? `Changes could not be checked: ${source.freshnessError}`
    : freshness
      ? `${findings} · last check ${formatInvestigationTimestamp(freshness.checkedAt)}`
      : "Checking whether records changed…";

  return (
    <Dialog open={open} onOpenChange={onOpenChange}>
      <DialogContent aria-labelledby={titleId} aria-describedby={helpId} className="max-w-2xl">
        <DialogCloseButton label="Close investigations" onClick={close} />
        <DialogHeader>
          <DialogTitle id={titleId}>Investigations</DialogTitle>
          <DialogDescription id={helpId}>
            Keep a question, the pages you used to answer it, with their scope and filters, and figures to check again. {storageText} Reopening a
            page shows the record as it is now, which may differ from when you added it.
          </DialogDescription>
        </DialogHeader>

        <div className="space-y-4">
          {source.hostUnavailableReason ? (
            <p className="text-sm text-muted-foreground">
              The host's investigations could not be read ({source.hostUnavailableReason}). Until it answers, new investigations stay in this browser.
            </p>
          ) : null}

          {list.unsaved ? (
            <p role="alert" className="text-sm text-danger">
              Not saved. This browser could not store your latest change, so it will be lost when this page reloads.
              Copy anything you need, then free up or allow site data for this browser.
            </p>
          ) : null}

          {list.localOnlyCount > 0 ? (
            <div className="flex items-center justify-between gap-3 rounded-md border border-border/60 px-3 py-2 text-sm">
              <span>
                {list.localOnlyCount} {list.localOnlyCount === 1 ? "investigation is" : "investigations are"} still only in this browser.
              </span>
              <Button type="button" size="sm" variant="outline" disabled={busy} onClick={() => void run(source.moveLocalToHost)}>
                Move to host
              </Button>
            </div>
          ) : null}

          <section aria-label="Start an investigation" className="space-y-2">
            <label className="text-sm font-medium text-foreground" htmlFor={`${titleId}-question`}>
              Question
            </label>
            <div className="flex gap-2">
              <Input
                id={`${titleId}-question`}
                value={question}
                maxLength={INVESTIGATION_QUESTION_MAX}
                placeholder="Why does the AAPL mark differ between providers on 30 Nov?"
                onChange={(event) => setQuestion(event.target.value)}
                onKeyDown={(event) => {
                  if (event.key === "Enter") {
                    event.preventDefault();
                    start();
                  }
                }}
              />
              <Button type="button" size="sm" disabled={startDisabled} onClick={start}>
                Start
              </Button>
            </div>
          </section>

          {message ? <p role="status" aria-live="polite" className="text-sm text-muted-foreground">{message}</p> : null}

          {list.investigations.length === 0 ? (
            <p className="text-sm text-muted-foreground">No investigations yet. Start one with the question you are working on.</p>
          ) : (
            <section aria-label="Your investigations" className="space-y-1">
              <div className="eyebrow-label">Your investigations</div>
              <ul className="grid gap-1">
                {list.investigations.map((item) => (
                  <li key={item.id} className="flex items-center justify-between gap-2 rounded-md border border-border/60 px-3 py-2 text-sm">
                    <button
                      type="button"
                      aria-pressed={item.id === source.activeId}
                      className="min-w-0 flex-1 truncate text-left font-medium focus-visible:outline-hidden focus-visible:ring-2 focus-visible:ring-primary/40"
                      onClick={() => source.setActive(item.id === source.activeId ? null : item.id)}
                    >
                      {item.question}
                    </button>
                    <span className="shrink-0 text-xs text-muted-foreground">
                      {item.id === source.activeId ? "Active · " : ""}{item.pages.length} {item.pages.length === 1 ? "page" : "pages"}
                    </span>
                  </li>
                ))}
              </ul>
            </section>
          )}

          {active ? (
            <section aria-label={`Active investigation: ${active.question}`} className="space-y-3 border-t border-border pt-3">
              <div className="flex items-start justify-between gap-3">
                <div className="min-w-0">
                  <div className="eyebrow-label">Active investigation</div>
                  <div className="mt-1 font-semibold">{active.question}</div>
                  <div className="text-xs text-muted-foreground">Started {formatInvestigationTimestamp(active.createdAt)}</div>
                </div>
                {currentPage ? (
                  <Button
                    type="button"
                    size="sm"
                    variant="outline"
                    disabled={busy || pagePresent}
                    disabledReason={pagePresent ? "This page is already in the investigation" : null}
                    onClick={() => void run(() => source.addPage(currentPage))}
                  >
                    Add {currentPage.label}
                  </Button>
                ) : null}
              </div>

              {active.revision !== null && active.pages.length + active.figures.length > 0 ? (
                <div className="flex items-center justify-between gap-3 text-xs text-muted-foreground">
                  <span aria-live="polite">{freshnessSummary}</span>
                  <Button type="button" size="sm" variant="ghost" disabled={busy} onClick={() => void checkFreshness()}>
                    Check again
                  </Button>
                </div>
              ) : null}

              {active.pages.length === 0 ? (
                <p className="text-sm text-muted-foreground">No pages yet. Open a page that helps answer the question, then add it.</p>
              ) : (
                <ol className="grid gap-1" aria-label="Pages in this investigation">
                  {active.pages.map((page) => {
                    const pageFreshness = freshnessByRoute.get(page.route);
                    return (
                      <li key={page.route} className="flex items-center justify-between gap-2 rounded-md border border-border/60 px-3 py-2 text-sm">
                        <Link
                          to={page.route}
                          className="min-w-0 flex-1 focus-visible:outline-hidden focus-visible:ring-2 focus-visible:ring-primary/40"
                          aria-label={`Reopen ${page.label}, added ${formatInvestigationTimestamp(page.addedAt)}${pageFreshness ? `, ${freshnessLabel(pageFreshness)}` : ""}`}
                          onClick={close}
                        >
                          <span className="block truncate font-medium">{page.label}</span>
                          <span className="block truncate font-mono text-xs text-muted-foreground" title={page.route}>{page.route}</span>
                          <FreshnessNote freshness={pageFreshness} />
                        </Link>
                        <span className="shrink-0 text-xs text-muted-foreground">Added {formatInvestigationTimestamp(page.addedAt)}</span>
                        <Button
                          type="button"
                          size="sm"
                          variant="ghost"
                          disabled={busy}
                          aria-label={`Remove ${page.label} from this investigation`}
                          onClick={() => void run(() => source.removePage(page.route))}
                        >
                          Remove
                        </Button>
                      </li>
                    );
                  })}
                </ol>
              )}

              <InvestigationFigures
                figures={active.figures}
                checks={freshness ? freshness.figures ?? [] : source.freshnessError ? [] : null}
                busy={busy}
                onOpen={close}
                onRemove={(figureId) => void run(() => source.removeFigure(figureId))}
              />

              <TextArea
                label="Your notes (not a record; only you see them)"
                value={notes}
                maxLength={INVESTIGATION_NOTES_MAX}
                rows={4}
                onChange={(event) => editNotes(event.target.value)}
              />

              <div className="flex justify-end gap-2">
                {armedDelete === active.id ? (
                  <>
                    <Button type="button" size="sm" variant="ghost" onClick={() => setArmedDelete(null)}>Keep it</Button>
                    <Button type="button" size="sm" variant="destructive" disabled={busy} onClick={() => closeInvestigation(active.id)}>
                      Confirm close
                    </Button>
                  </>
                ) : (
                  <Button type="button" size="sm" variant="outline" onClick={() => setArmedDelete(active.id)}>
                    Close investigation…
                  </Button>
                )}
              </div>
            </section>
          ) : null}
        </div>
      </DialogContent>
    </Dialog>
  );
}

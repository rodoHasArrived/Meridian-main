import { useEffect, useId, useState } from "react";
import { Link } from "react-router-dom";
import { Button } from "@/components/ui/button";
import { Dialog, DialogCloseButton, DialogContent, DialogDescription, DialogHeader, DialogTitle } from "@/components/ui/dialog";
import { Input } from "@/components/ui/input";
import { TextArea } from "@/components/ui/text-area";
import {
  INVESTIGATION_LIMIT,
  INVESTIGATION_NOTES_MAX,
  INVESTIGATION_PAGE_LIMIT,
  INVESTIGATION_QUESTION_MAX,
  addInvestigationPage,
  deleteInvestigation,
  getActiveInvestigation,
  removeInvestigationPage,
  setActiveInvestigation,
  setInvestigationNotes,
  startInvestigation,
  useInvestigations,
  useInvestigationsUnsaved,
  type AddInvestigationPageOutcome
} from "@/lib/investigations";
import { formatCompactTimestamp } from "@/lib/format";

interface InvestigationsDialogProps {
  /** Whose investigations these are (see lib/investigations); null when nobody is signed in. */
  owner: string | null;
  open: boolean;
  onOpenChange: (open: boolean) => void;
  /** The page the operator is on, offered as the next page to add. Null on pages without a name. */
  currentPage: { route: string; label: string } | null;
}

function formatInvestigationTimestamp(value: string): string {
  return Number.isNaN(Date.parse(value)) ? "at an unknown time" : formatCompactTimestamp(value);
}

const ADD_OUTCOME_TEXT: Record<AddInvestigationPageOutcome, string> = {
  added: "Added this page.",
  "already-present": "This page is already in the investigation.",
  full: `An investigation holds at most ${INVESTIGATION_PAGE_LIMIT} pages. Remove one first.`,
  "not-found": "That investigation no longer exists.",
  invalid: "This page cannot be added."
};

/**
 * Lists the operator's investigations and the pages gathered for the active one. Everything here
 * is personal and kept in this browser: an entry reopens a page, it never copies or changes a record.
 */
export function InvestigationsDialog({ owner, open, onOpenChange, currentPage }: InvestigationsDialogProps) {
  const state = useInvestigations(owner);
  const unsaved = useInvestigationsUnsaved(owner);
  const active = getActiveInvestigation(state);
  const titleId = useId();
  const helpId = useId();
  const [question, setQuestion] = useState("");
  const [message, setMessage] = useState<string | null>(null);
  const [armedDelete, setArmedDelete] = useState<string | null>(null);

  useEffect(() => {
    setArmedDelete(null);
  }, [active?.id]);

  useEffect(() => {
    if (!open) {
      setQuestion("");
      setMessage(null);
      setArmedDelete(null);
    }
  }, [open]);

  const atLimit = state.investigations.length >= INVESTIGATION_LIMIT;
  const close = () => onOpenChange(false);
  const start = () => {
    const created = startInvestigation(owner, question, currentPage);
    if (!created) {
      setMessage(atLimit
        ? `You can keep at most ${INVESTIGATION_LIMIT} investigations. Close one first.`
        : "Enter the question you are investigating.");
      return;
    }
    setQuestion("");
    setMessage(currentPage ? `Started, with ${currentPage.label} as its first page.` : "Started.");
  };

  return (
    <Dialog open={open} onOpenChange={onOpenChange}>
      <DialogContent aria-labelledby={titleId} aria-describedby={helpId} className="max-w-2xl">
        <DialogCloseButton label="Close investigations" onClick={close} />
        <DialogHeader>
          <DialogTitle id={titleId}>Investigations</DialogTitle>
          <DialogDescription id={helpId}>
            Keep a question and the pages you used to answer it, with their scope and filters.{" "}
            {owner === null
              ? "You are not signed in, so these are not saved and last only until this page reloads."
              : unsaved ? "For you only, in this browser." : "Saved in this browser for you only."}{" "}
            Reopening a page shows the record as it is now, which may differ from when you added it.
          </DialogDescription>
        </DialogHeader>

        <div className="space-y-4">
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
              <Button type="button" size="sm" disabled={atLimit} disabledReason={atLimit ? `At most ${INVESTIGATION_LIMIT} investigations` : null} onClick={start}>
                Start
              </Button>
            </div>
          </section>

          {unsaved ? (
            <p role="alert" className="text-sm text-danger">
              Not saved. This browser could not store your latest change, so it will be lost when this page reloads.
              Copy anything you need, then free up or allow site data for this browser.
            </p>
          ) : null}

          {message ? <p role="status" aria-live="polite" className="text-sm text-muted-foreground">{message}</p> : null}

          {state.investigations.length === 0 ? (
            <p className="text-sm text-muted-foreground">No investigations yet. Start one with the question you are working on.</p>
          ) : (
            <section aria-label="Your investigations" className="space-y-1">
              <div className="eyebrow-label">Your investigations</div>
              <ul className="grid gap-1">
                {state.investigations.map((item) => (
                  <li key={item.id} className="flex items-center justify-between gap-2 rounded-md border border-border/60 px-3 py-2 text-sm">
                    <button
                      type="button"
                      aria-pressed={item.id === state.activeId}
                      className="min-w-0 flex-1 truncate text-left font-medium focus-visible:outline-hidden focus-visible:ring-2 focus-visible:ring-primary/40"
                      onClick={() => setActiveInvestigation(owner, item.id === state.activeId ? null : item.id)}
                    >
                      {item.question}
                    </button>
                    <span className="shrink-0 text-xs text-muted-foreground">
                      {item.id === state.activeId ? "Active · " : ""}{item.pages.length} {item.pages.length === 1 ? "page" : "pages"}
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
                    disabled={active.pages.some((page) => page.route === currentPage.route)}
                    disabledReason={active.pages.some((page) => page.route === currentPage.route) ? "This page is already in the investigation" : null}
                    onClick={() => setMessage(ADD_OUTCOME_TEXT[addInvestigationPage(owner, active.id, currentPage)])}
                  >
                    Add {currentPage.label}
                  </Button>
                ) : null}
              </div>

              {active.pages.length === 0 ? (
                <p className="text-sm text-muted-foreground">No pages yet. Open a page that helps answer the question, then add it.</p>
              ) : (
                <ol className="grid gap-1" aria-label="Pages in this investigation">
                  {active.pages.map((page) => (
                    <li key={page.route} className="flex items-center justify-between gap-2 rounded-md border border-border/60 px-3 py-2 text-sm">
                      <Link
                        to={page.route}
                        className="min-w-0 flex-1 focus-visible:outline-hidden focus-visible:ring-2 focus-visible:ring-primary/40"
                        aria-label={`Reopen ${page.label}, added ${formatInvestigationTimestamp(page.addedAt)}`}
                        onClick={close}
                      >
                        <span className="block truncate font-medium">{page.label}</span>
                        <span className="block truncate font-mono text-xs text-muted-foreground" title={page.route}>{page.route}</span>
                      </Link>
                      <span className="shrink-0 text-xs text-muted-foreground">Added {formatInvestigationTimestamp(page.addedAt)}</span>
                      <Button
                        type="button"
                        size="sm"
                        variant="ghost"
                        aria-label={`Remove ${page.label} from this investigation`}
                        onClick={() => removeInvestigationPage(owner, active.id, page.route)}
                      >
                        Remove
                      </Button>
                    </li>
                  ))}
                </ol>
              )}

              <TextArea
                label="Your notes (not a record; only you see them)"
                value={active.notes}
                maxLength={INVESTIGATION_NOTES_MAX}
                rows={4}
                // Saved as typed: Escape and a click outside close the dialog without a blur.
                onChange={(event) => setInvestigationNotes(owner, active.id, event.target.value)}
              />

              <div className="flex justify-end gap-2">
                {armedDelete === active.id ? (
                  <>
                    <Button type="button" size="sm" variant="ghost" onClick={() => setArmedDelete(null)}>Keep it</Button>
                    <Button
                      type="button"
                      size="sm"
                      variant="destructive"
                      onClick={() => {
                        deleteInvestigation(owner, active.id);
                        setMessage("Investigation closed. No records were changed.");
                      }}
                    >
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

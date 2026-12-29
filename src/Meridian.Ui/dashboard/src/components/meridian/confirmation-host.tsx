import { useEffect, useId, useRef, useSyncExternalStore } from "react";
import { useLocation } from "react-router-dom";
import { Button } from "@/components/ui/button";
import { Dialog, DialogContent, DialogDescription, DialogHeader, DialogTitle } from "@/components/ui/dialog";
import { readPendingConfirmation, subscribeToConfirmations } from "@/lib/request-confirmation";

/**
 * Renders the question asked through `requestConfirmation`. Mount once, after the page content.
 * Focus starts on Cancel, stays in the dialog and returns to the control that asked.
 */
export function ConfirmationHost() {
  const pending = useSyncExternalStore(subscribeToConfirmations, readPendingConfirmation);
  const { pathname, search } = useLocation();
  const page = `${pathname}${search}`;
  const asked = useRef<{ id: number; page: string } | null>(null);
  const id = useId();

  // Leaving the page withdraws the question: its subject is no longer on screen.
  useEffect(() => {
    if (!pending) return;
    if (asked.current?.id !== pending.id) asked.current = { id: pending.id, page };
    else if (asked.current.page !== page) pending.settle(false);
  }, [page, pending]);

  return (
    <Dialog key={pending?.id ?? 0} open={pending !== null} onOpenChange={(open) => { if (!open) pending?.settle(false); }}>
      {pending ? (
        <DialogContent className="max-w-md" aria-labelledby={`${id}-title`} aria-describedby={`${id}-consequence`}>
          <DialogHeader>
            <DialogTitle id={`${id}-title`}>{pending.title}</DialogTitle>
            <DialogDescription id={`${id}-consequence`}>{pending.consequence}</DialogDescription>
          </DialogHeader>
          <div className="flex flex-wrap justify-end gap-2">
            <Button type="button" variant="outline" onClick={() => pending.settle(false)}>Cancel</Button>
            <Button type="button" variant={pending.destructive ? "destructive" : "default"} onClick={() => pending.settle(true)}>
              {pending.confirmLabel}
            </Button>
          </div>
        </DialogContent>
      ) : null}
    </Dialog>
  );
}

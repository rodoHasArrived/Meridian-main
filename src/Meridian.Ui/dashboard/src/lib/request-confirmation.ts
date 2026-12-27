/**
 * Asks the operator to confirm through the one shared dialog (ConfirmationHost, mounted by the
 * shell), so callers in hooks and view-models do not each own dialog state.
 *
 * Unlike `window.confirm` this does not block: read any state that may have moved on again after
 * the answer arrives. The answer is false when the operator cancels, presses Escape or leaves the
 * page, when a newer question replaces this one, and when no host is mounted to ask it.
 */
export interface ConfirmationRequest {
  /** The question, naming what it acts on. */
  title: string;
  /** What confirming does, including what cannot be undone. */
  consequence: string;
  confirmLabel: string;
  destructive?: boolean;
}

export interface PendingConfirmation extends ConfirmationRequest {
  id: number;
  settle: (confirmed: boolean) => void;
}

let pending: PendingConfirmation | null = null;
let sequence = 0;
const listeners = new Set<() => void>();

function publish(next: PendingConfirmation | null) {
  pending = next;
  listeners.forEach((listener) => listener());
}

export function requestConfirmation(request: ConfirmationRequest): Promise<boolean> {
  if (listeners.size === 0) return Promise.resolve(false);
  pending?.settle(false);
  return new Promise<boolean>((resolve) => {
    const id = ++sequence;
    publish({
      ...request,
      id,
      settle: (confirmed) => {
        if (pending?.id !== id) return;
        publish(null);
        resolve(confirmed);
      }
    });
  });
}

export function readPendingConfirmation(): PendingConfirmation | null {
  return pending;
}

export function subscribeToConfirmations(listener: () => void): () => void {
  listeners.add(listener);
  return () => {
    listeners.delete(listener);
    if (listeners.size === 0) pending?.settle(false);
  };
}

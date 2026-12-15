import { useEffect, useState } from "react";

/**
 * Shared stack of open overlays (dialogs, sheets, drawers, popovers, the command palette).
 *
 * Each overlay listens for Escape on `window`/`document`, so without coordination one Escape
 * reaches every open overlay and closes a nested save dialog together with the menu or sheet
 * that opened it. Overlays register here while open; only the most recently opened one
 * (the innermost) handles Escape and traps Tab, and it returns focus to its own trigger.
 */
interface OverlayEntry {
  token: symbol;
  modal: boolean;
}

const openOverlays: OverlayEntry[] = [];

export function pushOverlay(token: symbol, modal = true): void {
  removeOverlay(token);
  openOverlays.push({ token, modal });
}

export function removeOverlay(token: symbol): void {
  const index = openOverlays.findIndex((entry) => entry.token === token);
  if (index >= 0) {
    openOverlays.splice(index, 1);
  }
}

/** True when no overlay is registered above this one. Unregistered tokens are never on top. */
export function isTopOverlay(token: symbol): boolean {
  return openOverlays.length > 0 && openOverlays[openOverlays.length - 1].token === token;
}

/**
 * True when this overlay is registered and no modal overlay is open above it. Modal overlays
 * keep trapping Tab while a non-modal popover is open over them; a nested modal takes the trap.
 */
export function isTopModalOverlay(token: symbol): boolean {
  const index = openOverlays.findIndex((entry) => entry.token === token);
  return index >= 0 && openOverlays.slice(index + 1).every((entry) => !entry.modal);
}

export function openOverlayCount(): number {
  return openOverlays.length;
}

/**
 * Registers the calling overlay while `open` is true and returns a stable token for
 * `isTopOverlay`. Registration depends on `open` alone, so a re-rendered parent that passes a
 * new callback does not move an outer overlay above an inner one.
 */
export function useOverlayStackEntry(open: boolean, label = "overlay", modal = true): symbol {
  const [token] = useState(() => Symbol(label));

  useEffect(() => {
    if (!open) {
      return undefined;
    }
    pushOverlay(token, modal);
    return () => removeOverlay(token);
    // Re-registering on a `modal` change would move this overlay above newer ones.
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [open, token]);

  return token;
}

import { useCallback, useEffect, useRef, type MouseEvent as ReactMouseEvent } from "react";
import { isTopModalOverlay, isTopOverlay, useOverlayStackEntry } from "@/components/ui/overlay-stack";

const focusableSelector = [
  "a[href]",
  "button:not([disabled])",
  "textarea:not([disabled])",
  "input:not([disabled]):not([type='hidden'])",
  "select:not([disabled])",
  "summary",
  "[contenteditable='true']",
  "[tabindex]:not([tabindex='-1'])"
].join(",");

interface DialogInteractionOptions {
  open: boolean;
  onOpenChange?: (open: boolean) => void;
}

export interface DialogContentViewModel {
  role: "dialog";
  ariaModal: true;
  tabIndex: number;
  className: string;
}

export interface DialogCloseButtonOptions {
  label?: string;
  disabled?: boolean;
  disabledReason?: string | null;
}

export interface DialogCloseButtonViewModel {
  type: "button";
  ariaLabel: string;
  title: string;
  disabled: boolean;
  iconAriaHidden: true;
  className: string;
}

export function useDialogInteractionViewModel({ open, onOpenChange }: DialogInteractionOptions) {
  const overlayRef = useRef<HTMLDivElement>(null);
  const restoreFocusRef = useRef<HTMLElement | null>(null);
  const overlayToken = useOverlayStackEntry(open, "dialog");

  const requestClose = useCallback(() => {
    onOpenChange?.(false);
  }, [onOpenChange]);

  const handleDocumentKeyDown = useCallback((event: KeyboardEvent) => {
    if (!open) {
      return;
    }

    // Only the innermost open overlay handles Escape; a nested modal takes the Tab trap.
    if (event.key === "Escape" ? !isTopOverlay(overlayToken) : !isTopModalOverlay(overlayToken)) {
      return;
    }

    // Expanded calendars and comboboxes own their first Escape.
    if (event.key === "Escape" && event.target instanceof Element &&
      (event.target.closest('[role="combobox"][aria-expanded="true"]') ||
        event.target.closest('[data-date-field-open="true"]'))) {
      return;
    }

    if (shouldCloseDialogFromKey(event.key)) {
      event.preventDefault();
      requestClose();
      return;
    }

    if (event.key !== "Tab") {
      return;
    }

    const nextFocus = resolveDialogTabTarget(overlayRef.current, getActiveElement(), event.shiftKey);
    if (!nextFocus) {
      return;
    }

    event.preventDefault();
    nextFocus.focus();
  }, [open, overlayToken, requestClose]);

  useEffect(() => {
    if (!open || typeof window === "undefined") {
      return undefined;
    }

    window.addEventListener("keydown", handleDocumentKeyDown, true);
    return () => window.removeEventListener("keydown", handleDocumentKeyDown, true);
  }, [handleDocumentKeyDown, open]);

  useEffect(() => {
    if (!open) {
      return undefined;
    }

    restoreFocusRef.current = getActiveElement();

    const cancelFocus = scheduleFocus(() => {
      resolveInitialDialogFocus(overlayRef.current, getActiveElement())?.focus();
    });

    return () => {
      cancelFocus();

      const restoreFocus = restoreFocusRef.current;
      restoreFocusRef.current = null;

      if (restoreFocus?.isConnected) {
        restoreFocus.focus();
      }
    };
  }, [open]);

  const handleBackdropMouseDown = useCallback((event: ReactMouseEvent<HTMLDivElement>) => {
    if (shouldCloseDialogFromBackdrop(event.target, event.currentTarget)) {
      requestClose();
    }
  }, [requestClose]);

  return {
    overlayRef,
    handleBackdropMouseDown
  };
}

export function buildDialogContentViewModel(tabIndex = -1): DialogContentViewModel {
  return {
    role: "dialog",
    ariaModal: true,
    tabIndex,
    className: [
      "w-full max-w-lg",
      "max-h-[calc(100dvh-2rem)] overflow-y-auto overscroll-contain",
      "rounded-[var(--radius-dialog)] border border-border bg-card p-5 text-card-foreground shadow-[0_2px_6px_rgba(0,0,0,0.18)]",
      "focus-visible:outline-hidden focus-visible:ring-2 focus-visible:ring-primary/40"
    ].join(" ")
  };
}

export function buildDialogCloseButtonViewModel({
  label = "Close dialog",
  disabled = false,
  disabledReason = null
}: DialogCloseButtonOptions = {}): DialogCloseButtonViewModel {
  const title = disabled && disabledReason ? disabledReason : label;

  return {
    type: "button",
    ariaLabel: label,
    title,
    disabled,
    iconAriaHidden: true,
    className: [
      "inline-flex h-8 w-8 shrink-0 items-center justify-center rounded-[var(--radius-button)] border [outline-offset:-2px]",
      "border-border bg-transparent text-muted-foreground transition-colors duration-150",
      "hover:border-[var(--ws-border-hover)] hover:bg-[var(--ws-row-hover)] hover:text-foreground",
      "focus-visible:outline-hidden focus-visible:ring-2 focus-visible:ring-primary/40",
      "disabled:cursor-not-allowed disabled:opacity-50"
    ].join(" ")
  };
}

export function shouldCloseDialogFromKey(key: string): boolean {
  return key === "Escape";
}

export function shouldCloseDialogFromBackdrop(target: EventTarget, currentTarget: EventTarget): boolean {
  return target === currentTarget;
}

export function getFocusableDialogElements(root: HTMLElement | null): HTMLElement[] {
  if (!root) {
    return [];
  }

  return Array.from(root.querySelectorAll<HTMLElement>(focusableSelector))
    .filter((element) => element.tabIndex >= 0 && isDialogElementAvailable(element));
}

export function resolveInitialDialogFocus(
  root: HTMLElement | null,
  activeElement: Element | null = getActiveElement()
): HTMLElement | null {
  if (!root) {
    return null;
  }

  if (isHTMLElement(activeElement) && root.contains(activeElement) && activeElement !== root && isDialogElementAvailable(activeElement)) {
    return activeElement;
  }

  const preferred = root.querySelector<HTMLElement>("[data-dialog-autofocus], [autofocus]");
  if (preferred && isDialogElementAvailable(preferred) &&
    (preferred.tabIndex >= 0 || preferred.hasAttribute("tabindex") || preferred.isContentEditable)) {
    return preferred;
  }

  return getFocusableDialogElements(root)[0]
    ?? root.querySelector<HTMLElement>("[role='dialog']")
    ?? root;
}

export function resolveDialogTabTarget(
  root: HTMLElement | null,
  activeElement: Element | null,
  shiftKey: boolean
): HTMLElement | null {
  const focusableElements = getFocusableDialogElements(root);

  if (focusableElements.length === 0) {
    return resolveInitialDialogFocus(root, activeElement);
  }

  const first = focusableElements[0];
  const last = focusableElements[focusableElements.length - 1];

  if (!isHTMLElement(activeElement) || !focusableElements.includes(activeElement)) {
    return shiftKey ? last : first;
  }

  if (shiftKey && activeElement === first) {
    return last;
  }

  if (!shiftKey && activeElement === last) {
    return first;
  }

  return null;
}

function getActiveElement(): HTMLElement | null {
  if (typeof document === "undefined") {
    return null;
  }

  return isHTMLElement(document.activeElement) ? document.activeElement : null;
}

function isDialogElementAvailable(element: HTMLElement): boolean {
  if (element.matches(":disabled") || element.closest("[hidden], [inert], [aria-hidden='true']")) {
    return false;
  }

  const view = element.ownerDocument.defaultView;
  for (let ancestor: HTMLElement | null = element; ancestor; ancestor = ancestor.parentElement) {
    const style = view?.getComputedStyle(ancestor);
    if (style?.display === "none" || style?.visibility === "hidden" || style?.visibility === "collapse" || style?.contentVisibility === "hidden") return false;
    if (ancestor.tagName === "DETAILS" && !ancestor.hasAttribute("open") && ancestor !== element) {
      const summary = Array.from(ancestor.children).find((child) => child.tagName === "SUMMARY");
      if (!summary?.contains(element)) return false;
    }
  }
  return true;
}

function isHTMLElement(value: unknown): value is HTMLElement {
  return typeof HTMLElement !== "undefined" && value instanceof HTMLElement;
}

function scheduleFocus(callback: () => void): () => void {
  if (typeof window === "undefined") {
    return () => undefined;
  }

  if (typeof window.requestAnimationFrame === "function") {
    const frame = window.requestAnimationFrame(callback);
    return () => window.cancelAnimationFrame(frame);
  }

  const timeout = window.setTimeout(callback, 0);
  return () => window.clearTimeout(timeout);
}

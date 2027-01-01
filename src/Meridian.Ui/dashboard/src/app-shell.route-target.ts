// Lazy route modules and data-backed panels often mount hash targets after the
// shell route change. Wait briefly before falling back to the workbench landmark,
// then always disconnect the MutationObserver on a longer watchdog.
const ROUTE_FOCUS_FALLBACK_DELAY_MS = 4_000;
const ROUTE_FOCUS_WATCHDOG_DELAY_MS = 15_000;

export function focusRouteTargetWhenReady(
  root: HTMLElement | null,
  targetElementId: string | null,
  fallbackElementId: string
): () => void {
  // A delayed route or its fallback must not move focus out of an open dialog.
  const inModal = () => document.activeElement?.closest('[aria-modal="true"]');
  if (inModal()) return () => undefined;
  if (!targetElementId) {
    focusElementById(fallbackElementId, root);
    return () => undefined;
  }
  const requestedId = targetElementId;
  if (focusElementById(requestedId)) return () => undefined;

  // The signed-in shell can replace the workbench while a route is loading.
  // Observe its stable ancestor so lazy targets on the replacement are found too.
  const observer = new MutationObserver(checkTarget);
  observer.observe(document.body, { childList: true, subtree: true });
  const fallback = window.setTimeout(() => {
    if (!checkTarget()) focusElementById(fallbackElementId, root);
  }, ROUTE_FOCUS_FALLBACK_DELAY_MS);
  const watchdog = window.setTimeout(cleanup, ROUTE_FOCUS_WATCHDOG_DELAY_MS);

  function checkTarget() {
    if (!inModal() && !focusElementById(requestedId)) return false;
    cleanup();
    return true;
  }

  function cleanup() {
    window.clearTimeout(fallback);
    window.clearTimeout(watchdog);
    observer.disconnect();
  }

  return cleanup;
}

function focusElementById(targetElementId: string, fallbackElement?: HTMLElement | null): boolean {
  const target = document.getElementById(targetElementId) ?? (fallbackElement?.isConnected ? fallbackElement : null);
  if (!target) return false;

  const previousTabIndex = target.getAttribute("tabindex");
  if (!target.hasAttribute("tabindex")) {
    target.tabIndex = -1;
  }

  if (typeof target.scrollIntoView === "function") {
    target.scrollIntoView({ block: "start", inline: "nearest" });
  }
  try {
    target.focus({ preventScroll: true });
  } catch {
    target.focus();
  }

  if (previousTabIndex === null) {
    target.addEventListener("blur", () => target.removeAttribute("tabindex"), { once: true });
  }

  return true;
}

import { MAX_VIEW_STATE_TOKEN_LENGTH } from "@/lib/view-state-envelope";
import { Link2 } from "lucide-react";
import { carryScopeToSharedView, type AppShellOperatingScopeInput } from "@/app-shell.operating-scope";
import { Button } from "@/components/ui/button";
import { useToast } from "@/components/ui/toast";
import { copyTextToClipboard } from "@/lib/csv";

/** Links preserve the destination selectors and the other dimensions the sender retained. */
export function buildShareableLink(href: string, operatingScope: AppShellOperatingScopeInput | undefined): string {
  const url = new URL(href);
  const privateField = /password|secret|token|credential|api[-_]?key|draft|authorization|signature/i;
  if (url.username || url.password || (url.hash && !/^#[\w.-]+$/.test(url.hash))
    || [...url.searchParams.keys()].some(key => privateField.test(key) || url.searchParams.getAll(key).length > 1)) {
    throw new Error("Remove private or ambiguous parameters before sharing this view.");
  }
  if (operatingScope) carryScopeToSharedView(url, operatingScope);
  if (url.href.length > 4096 || (url.searchParams.get("view")?.length ?? 0) > MAX_VIEW_STATE_TOKEN_LENGTH) {
    throw new Error("This view is too large to share. Shorten its search or filters.");
  }
  return url.toString();
}

/**
 * Copies a link to this exact view: the URL (task mode, `view` table state, route scope) plus
 * the rest of the operator's scope, so a teammate opening it sees what the sender saw.
 */
export function CopyLinkButton({ operatingScope }: { operatingScope?: AppShellOperatingScopeInput } = {}) {
  const toast = useToast();

  const handleCopy = async () => {
    let link: string;
    try {
      link = buildShareableLink(window.location.href, operatingScope);
    } catch (error) {
      toast.danger("Copy failed", error instanceof Error ? error.message : "This view cannot be shared.");
      return;
    }
    const copied = await copyTextToClipboard(link);
    if (copied) {
      toast.success("Link copied", "The link includes the current route and shareable filters.");
    } else {
      toast.danger("Copy failed", "Copy the address from the browser bar instead.");
    }
  };

  return (
    <Button
      aria-label="Copy link to this view"
      onClick={() => void handleCopy()}
      size="sm"
      title="Copy link to this view"
      type="button"
      variant="ghost"
    >
      <Link2 aria-hidden="true" className="size-4" />
      <span>Copy link</span>
    </Button>
  );
}

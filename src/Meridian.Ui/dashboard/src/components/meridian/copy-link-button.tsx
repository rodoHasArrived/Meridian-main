import { Link2 } from "lucide-react";
import { carryScopeToSharedView, type AppShellOperatingScopeInput } from "@/app-shell.operating-scope";
import { Button } from "@/components/ui/button";
import { useToast } from "@/components/ui/toast";
import { copyTextToClipboard } from "@/lib/csv";

/** Links preserve the destination selectors and the other dimensions the sender retained. */
export function buildShareableLink(href: string, operatingScope: AppShellOperatingScopeInput | undefined): string {
  if (!operatingScope) {
    return href;
  }
  const url = new URL(href);
  carryScopeToSharedView(url, operatingScope);
  return url.toString();
}

/**
 * Copies a link to this exact view: the URL (task mode, `view` table state, route scope) plus
 * the rest of the operator's scope, so a teammate opening it sees what the sender saw.
 */
export function CopyLinkButton({ operatingScope }: { operatingScope?: AppShellOperatingScopeInput } = {}) {
  const toast = useToast();

  const handleCopy = async () => {
    const copied = await copyTextToClipboard(buildShareableLink(window.location.href, operatingScope));
    if (copied) {
      toast.success("Link copied", "Paste it to share this exact view.");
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

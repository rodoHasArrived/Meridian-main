/** Presentation shared by the two file-exchange screens: Holdings migration and Account activity. */
import type { ReactNode } from "react";
import { StatusBanner } from "@/components/ui/status-banner";
import type { HoldingsMigrationErrorView } from "@/screens/portfolio-holdings-migration.view-model";

export function saveBlob(blob: Blob, fileName: string) {
  if (typeof URL === "undefined" || typeof URL.createObjectURL !== "function") return;
  const url = URL.createObjectURL(blob);
  const anchor = document.createElement("a");
  anchor.href = url;
  anchor.download = fileName;
  anchor.click();
  setTimeout(() => URL.revokeObjectURL(url), 0);
}

export function ErrorState({ error }: { error: HoldingsMigrationErrorView }) {
  return <StatusBanner role="alert" tone={error.tone} title={error.title} detail={error.detail || undefined} />;
}

export function Field({ label, children }: { label: string; children: ReactNode }) {
  return (
    <div className="min-w-0">
      <dt className="text-xs text-muted-foreground">{label}</dt>
      <dd className="break-words font-mono text-sm text-foreground">{children}</dd>
    </div>
  );
}

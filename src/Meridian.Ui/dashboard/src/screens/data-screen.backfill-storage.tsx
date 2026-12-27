// Free space on the data volume, shown beside a backfill preview. It advises and never blocks.
import { StatusBanner } from "@/components/ui/status-banner";
import type { BackfillStorageCheck } from "@/types/operations-visibility";

export function BackfillStorageNotice({ storage }: { storage: BackfillStorageCheck }) {
  return storage.isLow || storage.freeBytes === null
    ? <StatusBanner className="mt-4" role="status" tone="warning" title={storage.isLow ? "Little free space for this backfill" : "Free space not known"}
        detail={`${storage.message}${storage.isLow ? " You can still submit." : ""}`} />
    : <p className="mt-4 text-xs text-muted-foreground">{storage.message} The size of this download is not estimated.</p>;
}

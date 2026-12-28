import { useEffect, useState } from "react";
import { Button } from "@/components/ui/button";
import { Select } from "@/components/ui/select";
import { listSecurityAssetClassDefinitions } from "@/lib/api/security-master-schema.api";

const defaultLoadClasses = () =>
  listSecurityAssetClassDefinitions().then((definitions) => definitions.map((definition) => definition.assetClass));

export interface SecurityBrowseControlsProps {
  assetClass: string;
  busy: boolean;
  /** Lists every active security by name, or those of one class. */
  onBrowse: (assetClass: string) => void;
  loadClasses?: () => Promise<string[]>;
}

/** Browse without a search: every active security by name, optionally one asset class. */
export function SecurityBrowseControls({ assetClass, busy, onBrowse, loadClasses = defaultLoadClasses }: SecurityBrowseControlsProps) {
  const [classes, setClasses] = useState<string[]>([]);

  useEffect(() => {
    let cancelled = false;
    // Without the list the filter offers only "All asset classes"; browsing and search still work.
    loadClasses().then((loaded) => { if (!cancelled) setClasses(loaded); }).catch(() => undefined);
    return () => { cancelled = true; };
  }, [loadClasses]);

  return (
    <div className="flex flex-wrap items-center gap-2">
      <Select className="h-9 w-56 text-sm" aria-label="Asset class filter" value={assetClass} onChange={(event) => onBrowse(event.target.value)}>
        <option value="">All asset classes</option>
        {[...new Set([...(assetClass ? [assetClass] : []), ...classes])].map((name) => <option key={name} value={name}>{name}</option>)}
      </Select>
      <Button type="button" size="sm" variant="outline" disabled={busy} onClick={() => onBrowse(assetClass)}>Browse securities</Button>
    </div>
  );
}

import { useEffect, useState } from "react";
import { useLocation, useNavigate } from "react-router-dom";
import { WORKSTATION_ROUTE_CATALOG } from "@/lib/workspace";

/** Opens Data providers with the bank form ready: the one place a bank login is linked or relinked. */
export const BANK_SETUP_ROUTE = `${WORKSTATION_ROUTE_CATALOG.dataProviders}?setup=bank`;

/**
 * Opens provider setup on the bank form when a link asks for it, and says whether the open form came
 * from that link. The parameter is dropped once used, so closing the form returns "Add provider" to
 * its usual first step and a reload does not reopen it. Nothing is saved until the operator submits.
 */
export function useBankSetupLink({ workstream, providerSetupOpen, openProviderSetup, updateProviderForm }: {
  workstream: string;
  providerSetupOpen: boolean;
  openProviderSetup: () => void;
  updateProviderForm: (field: "kind", value: string) => void;
}): boolean {
  const { hash, key, pathname, search } = useLocation();
  const navigate = useNavigate();
  const [linked, setLinked] = useState(false);
  const requested = workstream === "providers" && new URLSearchParams(search).get("setup") === "bank";
  // Runs before the effect below, so a link followed on first load still counts.
  useEffect(() => {
    if (!providerSetupOpen) setLinked(false);
  }, [providerSetupOpen]);
  useEffect(() => {
    if (!requested) return;
    openProviderSetup();
    updateProviderForm("kind", "plaid");
    setLinked(true);
    const remaining = new URLSearchParams(search);
    remaining.delete("setup");
    navigate({ pathname, search: remaining.toString(), hash }, { replace: true });
    // The setup callbacks change as the form changes; only following the link opens it.
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [key, requested]);
  return linked;
}

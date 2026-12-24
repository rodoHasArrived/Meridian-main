import { useEffect } from "react";
import { useLocation } from "react-router-dom";
import { WORKSTATION_ROUTE_CATALOG } from "@/lib/workspace";

/** Opens Data providers with the bank form ready: the one place a bank login is linked or relinked. */
export const BANK_SETUP_ROUTE = `${WORKSTATION_ROUTE_CATALOG.dataProviders}?setup=bank`;

export function isBankSetupLink(search: string): boolean {
  return new URLSearchParams(search).get("setup") === "bank";
}

/**
 * Opens provider setup on the bank form when a link asks for it, and returns the view model
 * unchanged. Following the link again reopens it. Nothing is saved until the operator submits.
 */
export function useBankSetupLink<T extends {
  workstream: string;
  openProviderSetup: () => void;
  updateProviderForm: (field: "kind", value: string) => void;
}>(vm: T): T {
  const { key, search } = useLocation();
  const { openProviderSetup, updateProviderForm, workstream } = vm;
  const requested = workstream === "providers" && isBankSetupLink(search);
  useEffect(() => {
    if (!requested) return;
    openProviderSetup();
    updateProviderForm("kind", "plaid");
    // The setup callbacks change as the form changes; only following the link opens it.
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [key, requested]);
  return vm;
}

import { useEffect, useRef, useState } from "react";
import { Button } from "@/components/ui/button";
import { Checkbox } from "@/components/ui/checkbox";
import { Input } from "@/components/ui/input";
import { StatusBanner } from "@/components/ui/status-banner";
import { describeApiError } from "@/lib/api-errors";
import { lookUpProviderAccount } from "@/lib/api/provider-ownership.api";
import type { ProviderCredentialFieldMetadata } from "@/types";

export interface ProviderAccountLookupProps {
  providerId: string;
  environment: string;
  fields: readonly ProviderCredentialFieldMetadata[];
  disabled?: boolean;
  /** The account the credentials belong to, with the credentials that proved it. */
  onFound: (externalAccountId: string, credentials: Record<string, string>) => void;
  lookUp?: typeof lookUpProviderAccount;
}

/**
 * Finds the provider account number from its credentials, so an operator setting up a connection does
 * not have to know it. The credentials go into one read-only request and are not saved by it.
 */
export function ProviderAccountLookup({ providerId, environment, fields, disabled = false, onFound, lookUp = lookUpProviderAccount }: ProviderAccountLookupProps) {
  const [values, setValues] = useState<Record<string, string>>({});
  const [acknowledged, setAcknowledged] = useState(false);
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState<string | null>(null);
  const [message, setMessage] = useState("");
  const request = useRef<AbortController | null>(null);
  const complete = fields.every(field => !field.required || values[field.name]?.trim());
  // Setup asks for the same acknowledgement before it tests live credentials.
  const needsAcknowledgement = environment.trim().toLowerCase() === "live" && !acknowledged;

  // An answer about another provider or environment names another account; it is dropped, not applied.
  useEffect(() => {
    setError(null);
    setMessage("");
    setBusy(false);
    setAcknowledged(false);
    return () => { request.current?.abort(); };
  }, [providerId, environment]);

  async function find() {
    if (busy || !complete || needsAcknowledgement) return;
    const controller = new AbortController();
    request.current = controller;
    const credentials = Object.fromEntries(Object.entries(values).filter(([, value]) => value.trim()));
    setBusy(true);
    setError(null);
    setMessage("");
    try {
      const result = await lookUp({ providerId, credentials, environment }, { signal: controller.signal });
      if (controller.signal.aborted) return;
      if (result.status !== "Verified" || !result.externalAccountId) {
        setError(result.message);
        return;
      }
      setValues({});
      setMessage(result.message);
      onFound(result.externalAccountId, credentials);
    } catch (reason) {
      if (!controller.signal.aborted) setError(describeApiError(reason, "The account could not be looked up. Try again or enter it by hand.").summary);
    } finally {
      if (!controller.signal.aborted) setBusy(false);
    }
  }

  return (
    <details className="rounded-md border border-border/70 px-3 py-2 text-xs">
      <summary className="cursor-pointer font-medium">Find the account number from its credentials</summary>
      <div className="mt-2 grid gap-2">
        <div className="grid gap-2 md:grid-cols-2">
          {fields.map(field => <label key={field.name} className="grid gap-1 font-medium text-muted-foreground">{field.label}
            <Input type={field.inputKind === "Password" ? "password" : "text"} autoComplete={field.inputKind === "Password" ? "new-password" : "off"}
              aria-label={`Account lookup ${field.label}`} value={values[field.name] ?? ""} disabled={busy || disabled}
              onChange={event => {
                const value = event.target.value;
                setValues(previous => ({ ...previous, [field.name]: value }));
                setError(null);
              }} />
          </label>)}
        </div>
        {environment.trim().toLowerCase() === "live" ? <Checkbox checked={acknowledged} disabled={busy || disabled}
          onCheckedChange={setAcknowledged} label="Look up the account with credentials for a live provider account." /> : null}
        <Button type="button" size="sm" variant="outline" className="w-fit" disabled={busy || disabled || !complete || needsAcknowledgement} aria-busy={busy}
          disabledReason={busy ? "Wait for the current lookup to finish." : disabled ? "Wait for the current request to finish." : !complete ? "Enter the required credentials first." : "Confirm that these are live credentials first."}
          onClick={() => void find()}>{busy ? "Finding account…" : "Find account"}</Button>
        <p className="text-muted-foreground">Makes one read-only request to the provider ({environment || "default environment"}). The lookup does not save the credentials.</p>
        {error ? <StatusBanner tone="warning" role="alert" title="Account not found" detail={error} /> : null}
        <p aria-live="polite" aria-label="Account lookup status" className="text-muted-foreground">{message}</p>
      </div>
    </details>
  );
}

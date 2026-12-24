import { useState } from "react";
import { CopyPlus } from "lucide-react";
import { Button } from "@/components/ui/button";
import { describeApiError } from "@/lib/api-errors";
import { getSecurityInstrumentTerms } from "@/lib/api/security-instrument-terms.api";
import { getSecurityAssetClassDefinition, type SecurityAssetClassDefinition } from "@/lib/api/security-master-schema.api";
import type { SecurityInstrumentTerms } from "@/types/security-instrument-terms";
import { SecurityCreateDraftPanel } from "./security-create-draft";
import { creatableAssetClasses, createDraftFormFromSimilar, similarSourceRefusal, unenterableRequiredTerms, type CreateDraftForm } from "./security-create-draft.view-model";

export interface SecurityStartSimilarProps {
  securityId: string;
  name: string;
  loadTerms?: (securityId: string) => Promise<SecurityInstrumentTerms>;
  loadSchema?: (assetClass: string) => Promise<SecurityAssetClassDefinition>;
}

const defaultLoadSchema = (assetClass: string) => getSecurityAssetClassDefinition(assetClass);

type State =
  | { status: "idle" }
  | { status: "loading" }
  | { status: "open"; form: CreateDraftForm }
  | { status: "refused"; message: string };

/**
 * Starts a creation draft from the selected security: its terms are copied and marked, while the name,
 * identifiers, dates, prices and deal amounts are left for the operator. Nothing is written until the draft is staged.
 */
export function SecurityStartSimilar({
  securityId, name,
  loadTerms = (id) => getSecurityInstrumentTerms(id),
  loadSchema = defaultLoadSchema
}: SecurityStartSimilarProps) {
  const [state, setState] = useState<State>({ status: "idle" });

  async function start() {
    setState({ status: "loading" });
    try {
      const terms = await loadTerms(securityId);
      const refusal = similarSourceRefusal(terms, name);
      if (refusal) {
        setState({ status: "refused", message: refusal });
        return;
      }
      const schema = await loadSchema(terms.assetClass);
      if (creatableAssetClasses([schema]).length === 0) {
        const lists = unenterableRequiredTerms(schema);
        setState({
          status: "refused",
          message: lists.length > 0
            ? `${schema.assetClass} needs ${lists.join(", ").toLowerCase()}, which this form cannot enter. Import the security instead.`
            : `${schema.assetClass} is created from an approved profile, not from its terms.`
        });
        return;
      }
      setState({ status: "open", form: createDraftFormFromSimilar(terms, name, schema) });
    } catch (error) {
      setState({ status: "refused", message: describeApiError(error, "The terms of this security could not be read.").summary });
    }
  }

  if (state.status === "open") {
    return <SecurityCreateDraftPanel initial={state.form} loadSchema={loadSchema} onCancel={() => setState({ status: "idle" })} />;
  }
  return (
    <div className="flex flex-wrap items-center gap-3 text-sm">
      <Button type="button" variant="outline" size="sm" onClick={() => void start()} disabled={state.status === "loading"}>
        <CopyPlus className="h-4 w-4" aria-hidden />
        {state.status === "loading" ? "Reading terms…" : "Start a similar security"}
      </Button>
      {state.status === "refused" ? <p role="alert" className="text-danger">{state.message}</p> : null}
    </div>
  );
}

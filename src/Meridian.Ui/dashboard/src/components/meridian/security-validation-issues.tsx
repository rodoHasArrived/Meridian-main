import { Link } from "react-router-dom";
import { Badge } from "@/components/ui/badge";
import { pluralizeCount } from "@/lib/format";
import type { SecurityValidationIssue, SecurityValidationReport } from "@/types/security-master-trust";
import { passportFieldHref } from "./security-master-finding-links";

export interface SecurityValidationIssuesProps {
  securityId: string;
  report: SecurityValidationReport;
}

const isBlocking = (issue: SecurityValidationIssue) => issue.severity === "Error" || issue.severity === "Critical";

/** "assetSpecificTerms.couponRate" → "Coupon rate". */
export function validationFieldLabel(fieldPath: string): string {
  const words = (fieldPath.split(".").pop() ?? fieldPath)
    .replace(/\[\d+\]$/, "")
    .replace(/([a-z0-9])([A-Z])/g, "$1 $2")
    .toLowerCase();
  return words.charAt(0).toUpperCase() + words.slice(1);
}

/**
 * Why the server blocks this record or asks for a review: each issue with its suggested action and, for a
 * term the passport editor can change, a link that opens the editor on that term.
 */
export function SecurityValidationIssues({ securityId, report }: SecurityValidationIssuesProps) {
  const blocking = report.issues.filter(isBlocking);
  const others = report.issues.filter((issue) => !isBlocking(issue));
  if (report.issues.length === 0) return null;

  return (
    <div className="space-y-2">
      {blocking.length > 0 ? (
        <section className="space-y-2" aria-label="Why this security is blocked">
          <h3 className="text-sm font-semibold text-foreground">
            {pluralizeCount(blocking.length, "issue")} to fix before this security can be relied on
          </h3>
          <IssueList securityId={securityId} issues={blocking} />
        </section>
      ) : null}
      {others.length > 0 ? (
        <details className="text-sm">
          <summary className="cursor-pointer text-muted-foreground">Not blocking: {pluralizeCount(others.length, "other note")}</summary>
          <div className="mt-2"><IssueList securityId={securityId} issues={others} /></div>
        </details>
      ) : null}
    </div>
  );
}

function IssueList({ securityId, issues }: { securityId: string; issues: SecurityValidationIssue[] }) {
  return (
    <ul className="space-y-2">
      {issues.map((issue, index) => (
        <li key={`${issue.code}-${index}`} className="space-y-1 rounded-md border border-border/60 bg-secondary/25 px-3 py-2 text-sm">
          <div className="flex flex-wrap items-center gap-2">
            <Badge variant={isBlocking(issue) ? "danger" : "warning"}>{issue.severity}</Badge>
            <span className="font-medium text-foreground">{issue.title}</span>
            <span className="font-mono text-xs text-muted-foreground">{issue.code}</span>
          </div>
          <p className="text-muted-foreground">{issue.message}</p>
          <p className="text-foreground">{issue.suggestedAction}</p>
          <IssueFields securityId={securityId} fields={issue.affectedFields} />
        </li>
      ))}
    </ul>
  );
}

function IssueFields({ securityId, fields }: { securityId: string; fields: string[] }) {
  if (fields.length === 0) return null;
  return (
    <p className="flex flex-wrap items-center gap-x-3 gap-y-1 text-xs">
      <span className="text-muted-foreground">Fields:</span>
      {fields.map((field) => {
        const href = passportFieldHref(securityId, field);
        const label = validationFieldLabel(field);
        return href
          ? <Link key={field} className="text-primary underline" to={href} aria-label={`Edit ${label} in the passport`}>{label}</Link>
          : <span key={field}>{label}</span>;
      })}
    </p>
  );
}

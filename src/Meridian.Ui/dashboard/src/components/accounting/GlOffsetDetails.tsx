export type GlOffsetReview = { kind: "unavailable"; reason: string } | {
  kind: "review";
  scope: string;
  mapping?: string | null;
  currency: string;
  positive: string;
  negative: string;
  within: string;
  across: string;
  net: string;
  lines: {
    debit: string;
    credit: string;
    internal: string;
    net: string;
    row: {
      rowId: string;
      accountCode: string;
      accountName: string;
      status: string;
      detail: string;
      externalDebitExact?: string | null;
      externalCreditExact?: string | null;
      meridianDebitExact?: string | null;
      meridianCreditExact?: string | null;
      externalEvidenceReferences?: string[];
      meridianEvidenceReferences?: string[];
      evidenceRef: string | null;
    };
  }[];
};

export function GlOffsetDetails({ review }: { review: GlOffsetReview }) {
  if (review.kind === "unavailable") {
    return <p className="px-3 py-2 text-sm">GL offset review unavailable. {review.reason}</p>;
  }
  const { currency, lines } = review;
  return (
    <details className="min-w-0 break-words border-t px-3 py-2 text-sm tabular-nums">
      <summary className="cursor-pointer font-medium">
        GL offsets ({currency}) · Across accounts {review.across} · Within accounts {review.within} · Net {review.net}
      </summary>
      <p className="my-2 text-xs text-muted-foreground">
        Provider · Fund · Import · Reconciliation · Start · End · Generated<br />
        {review.scope}<br />Mapping profile {review.mapping || "not supplied"}
      </p>
      <p>External GL less Meridian, using reported balances. Positive account differences {review.positive} and
        negative differences {review.negative} leave {review.net} {currency}. Across accounts counts the smaller
        opposing magnitude once. Within accounts counts the shared part of same-direction debit and credit differences.</p>
      <p className="my-2">All four totals agree with their rows. Inspect mappings and reporting basis before
        investigating entries. Offsets alone establish neither a posting error nor a loss. Source statuses still apply.</p>
      {lines.length === 0 ? <p>No differing amounts or open rows in this comparison.</p> : (
        <ul aria-label="GL differences and open rows">
          {lines.map(({ row, debit, credit, internal, net }) => (
            <li key={row.rowId} className="border-t py-2">
              <details>
                <summary className="cursor-pointer">
                  {row.accountCode} · {row.accountName} · {row.status} · Net {net} · Within {internal}
                </summary>
                <p>Debit difference {debit} less credit difference {credit} gives {net} {currency}.</p>
                <p>{row.rowId} · {row.detail}</p>
                <p>External debit / credit {row.externalDebitExact} / {row.externalCreditExact}
                  {" · "}{row.externalEvidenceReferences?.join(", ") || row.evidenceRef || "Reference unavailable"}</p>
                <p>Ledger debit / credit {row.meridianDebitExact} / {row.meridianCreditExact}
                  {" · "}{row.meridianEvidenceReferences?.join(", ") || "Reference unavailable"}</p>
              </details>
            </li>
          ))}
        </ul>
      )}
    </details>
  );
}

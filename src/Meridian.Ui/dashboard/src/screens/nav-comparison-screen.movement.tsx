import { Link } from "react-router-dom";
import { isIsoDate } from "@/lib/reporting-periods";
import { WORKSTATION_ROUTE_CATALOG } from "@/lib/workspace";
import type { LedgerBook } from "@/types";
import { BookNavBridge } from "./accounting-screen.fund-nav-review";

const dateOnly = (value: string | null | undefined) => {
  const date = value?.slice(0, 10) ?? "";
  return isIsoDate(date) ? date : "";
};

function unavailable(books: LedgerBook[] | null | undefined, eligible: LedgerBook[]): string {
  if (books === undefined) return "Loading ledger books…";
  if (books === null) return "The ledger books could not be read, so the change cannot be explained here.";
  if (eligible.length === 0) return "No ledger book owned by a legal entity belongs to this fund, so the change cannot be explained here.";
  return `This fund has ${eligible.length} ledger books: ${eligible.map(book => book.displayName).join(", ")}. Each one has its own answer, so none is chosen for you.`;
}

/**
 * Why a fund's net assets moved. The explanation is per ledger book, so it is offered here only when
 * the fund has exactly one the server can explain. Otherwise it says why and links to the register.
 */
export function FundNavMovement({ books, fundProfileId, from, to }: {
  books: LedgerBook[] | null | undefined; fundProfileId: string; from?: string | null; to?: string | null;
}) {
  const eligible = (books ?? []).filter(book => book.fundStructureNodeKind === "Entity"
    && book.fundProfileId?.trim().toLowerCase() === fundProfileId.toLowerCase());
  const book = eligible.length === 1 ? eligible[0] : null;
  const opening = dateOnly(from);
  const closing = dateOnly(to);
  return <section aria-label="Why NAV changed" className="space-y-3 rounded-md border p-3">
    <h3 className="text-sm font-medium">Why NAV changed</h3>
    {book ? <>
      <p className="text-sm text-muted-foreground">
        Splits the change in {book.displayName} into money in or out, gains, income and costs. The comparison above can use a different ledger source, so the totals may differ.
      </p>
      <BookNavBridge key={`${book.ledgerBookId}:${opening}:${closing}`} ledgerBookId={book.ledgerBookId} currency={book.baseCurrency}
        initialFrom={opening} initialTo={closing} />
    </> : <>
      <p role="status" className="text-sm text-muted-foreground">{unavailable(books, eligible)}</p>
      {books === undefined ? null : <Link className="text-sm underline underline-offset-2" to={WORKSTATION_ROUTE_CATALOG.accountingCapitalAccounts}>
        Open the unit register to choose a ledger book</Link>}
    </>}
  </section>;
}

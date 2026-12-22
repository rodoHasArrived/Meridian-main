# Investor unit register

**Owner:** Accounting and Ledger

Use the investor unit register to keep who owns a share class, the price each investor dealt at, and
what each investor earned in a period. It replaces a spreadsheet of units. It posts no journal, pays
no one and publishes no statement.

Open **Accounting → Capital accounts → Investor unit register**. You need an entity-owned ledger book
and the same permission as capital calls. Fund, legal entity and currency come from the book.

## Record activity

1. **Open the class** with its inception price and date. Neither can be changed later.
2. **Record a dealing.** Enter the class valuation before the orders, then the orders. Leave a value
   empty when you do not have it: an empty value stops the price, and a zero does not. Include unpaid
   redemptions and distributions as liabilities. Enter a cash receipt reference only for cash the
   bank has confirmed. A subscription without one stays pending and gets no units.
3. **Price dealing**, check the result, then **Propose dealing**. Units do not change yet.
4. **A different operator approves it.** The proposer can only reject, which withdraws it. One
   proposal can be open at a time.
5. **Record a distribution** the same way. Holders at the close of the record date are entitled,
   including anyone who dealt that day. The amounts are payable, not paid.

Record activity in date order. To change the past, use **Correct** on the approved row.

## Check a dealing

**Investment movement** is the change in net assets since the previous dealing, leaving out money
paid in or out. A gain you cannot explain usually means an unpaid redemption or distribution was left
out of the valuation.

**Compare with posted journals** matches each order to journals whose fund event ID is the order ID.
Use the order ID as the fund event when you prepare the subscription or redemption journal. The
comparison covers subscriptions and redemptions. It does not cover distributions.

## Correct a mistake

A correction replaces one approved dealing or distribution at the same date, and needs its own
approval. The original stays readable as **Superseded**. Later dealings keep the price they were
dealt at. If their own valuation would now give a different result, the **Review** column says so
until you correct them too. A correction that would leave an investor with negative units is refused.

If the activity should never have been recorded, or its date is wrong, choose **Correct**, then
**Withdraw it instead**. Once approved it has no effect and its date is free again.

## Retain a statement

**Build an investor statement** uses the prices retained on the opening and closing dates. If there
is none on a date, enter the approved price or the values stay unavailable. You cannot retain a
statement while a value is missing, a proposal in the period is undecided, or activity in the period
needs review.

A retained statement never changes. After a correction the list shows that the register has changed
since, and **Review** names each investor who would read differently. Reissuing it to investors is a
separate reporting decision.

To see what was known at an earlier time, set **As it was known at (UTC)**.

## Worked example

These figures are synthetic.

| Date | Activity | Result |
| --- | --- | --- |
| 2 Jan | A subscribes 1,000,000 at 10 | 100,000 units |
| 31 Mar | Net assets 1,000,000. B subscribes 200,000 | Price 10, 20,000 units |
| 30 Jun | Net assets 1,320,000. A redeems 10,000 units | Price 11, 110,000 payable, investment movement 120,000 |
| 30 Sep | 11,000 declared, net assets 1,210,000 | A 9,000, B 2,000, price falls to 10.90 |

For the whole period A earned 100,000 and B 20,000, which together are the 120,000 the class earned.
If June's net assets are corrected to 1,308,000, A's redemption becomes 109,000 and A's result falls
by 1,000. B is unaffected.

## Limits

One currency per class. No fees, equalisation, swing pricing, gates, notice periods, transfers
between investors or reinvestment. It does not track whether a payable was paid.

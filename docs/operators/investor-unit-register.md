# Investor unit register

**Owner:** Accounting and Ledger

Use the investor unit register to keep who owns a share class, the price each investor dealt at, and
what each investor earned in a period. It replaces a spreadsheet of units. It drafts journals for
approval but posts none itself, pays no one and publishes no statement.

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

**Fill valuation from the ledger** reads the valuation for the valuation date from posted journals,
before the day's dealing. In a book with one class it lists every asset and liability balance. In a
book with several classes it gives each class its net assets after the classes' last common dealing,
less what the class distributed since, plus its share of the book's performance since. The share is in
proportion to the net assets after that dealing, and a distribution in between does not change it.
Fully redeemed classes take no share. If the class figures do not add up to the book's net assets, for
example because a distribution's journal is not posted yet, no figure is offered and the reason says
so. If the class already dealt at that valuation date, the figure is before that dealing: add what it
brought in, or take off what it paid out, before you price a second one. An account evidenced in another functional currency comes back with no amount, so the price stops instead of
using an unconverted figure. You still price, propose and approve the dealing.

**Check strikes against the ledger** compares the net assets each dealing was priced on with the
ledger as it reads now. A journal back-dated to before a valuation date, or an FX revaluation
corrected after the strike, shows as **Differs** on every dealing it changes. A book with several
classes is compared only on dates every class that still has units dealt. A distribution on the
dealing day is paid to the holders after that dealing, so it is left out of the comparison. When a
class deals twice at one valuation date, each dealing is compared as it stood before the first. While a
dealing differs, no statement ending on or after its dealing date can be retained, including later
periods, because the units it priced are in their opening balances. Correct the dealing or the journal
first.

**Explain why net assets moved** splits the change between two closes into subscriptions,
redemptions, distributions and other capital, and into realized and unrealized gains, FX, income,
management fees, performance fees and other expenses, each by account. The categories add up to the
change exactly. Anything left over is shown as unexplained and means a journal is unbalanced or out
of scope. **Portfolio → NAV** offers the same explanation when the fund has one legal-entity ledger book. The answer names its dates and clears when you change them.

**Compare with posted journals** sets each order and each investor's distribution beside the journals
that carry its fund event. For an order, the fund event is the order ID. For a distribution, it is
the class and distribution IDs joined by a colon, such as `class-a:dist-1`. The **Unpaid** column
shows what each investor is still owed, whether or not the payable is posted.

## Post what was approved

1. On a row marked **Not posted**, choose **Prepare journals**. This drafts one journal for each
   investor in that dealing or distribution. Enter an investor's capital account the first time. After
   that the posted account is used, and a different one is refused.
2. Add Evidence Vault references if the activity was recorded without any. The documents must
   already be accepted.
3. Submit, approve and post the drafts in **Journal entries**. A different operator approves them.

| Approved activity | Debit | Credit | Date |
| --- | --- | --- | --- |
| Subscription | Cash | Investor Capital | Dealing date |
| Redemption | Investor Capital | Redemption Payable | Dealing date |
| Distribution | Investor Capital | Fund Distribution Payable | Record date |
| Payment of either | The payable | Cash | Date paid |

The date must fall in an open accounting period. If an account is missing from the chart, the draft
says so; add the account, then validate the draft.

Each draft is checked against the register when it is submitted, approved and posted. If the dealing
was corrected or withdrawn in the meantime, or the draft's amount or date was edited, it cannot go
further. Reject it and prepare it again. To replace a posted journal, reverse it, post the reversal,
then prepare the journals again.

## Record a payment

Once the payable is posted, choose **Record payment** on its row. Enter the amount and date the bank
paid, the bank reference, and accepted bank evidence. This drafts a journal; it does not send money.
Part payments are allowed. A payment larger than what is owed is refused, counting payments still
waiting in the journal queue. The same bank reference for the same row is treated as one payment.

## Plan cash

**Plan cash for what this book owes** builds a dated cash plan from every class register and
commitment in the book. It reads unpaid redemptions and distributions, subscriptions waiting for
cash, and capital calls that are posted but not received. You enter only the bank balance, its source,
and how many days after dealing a redemption is paid. That number is your assumption, because the
register holds no payment terms.

If you leave the bank balance empty, no balance is shown. The cash posted in the book appears beside
it for comparison and is never used in its place. A payment you have made but not posted still counts
as owed. The plan is not saved.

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

One currency per class. No class-level fees, equalisation, swing pricing, gates, notice periods,
transfers between investors or reinvestment. Fees accrue at book level through recurring journals,
so the multi-class allocation shares them by net assets; a fee charged to one class only needs to
be valued by hand.

- Subscription cash that arrives before the dealing date is posted on the dealing date. A liability
  for money received in advance is not modelled.
- Bank evidence for a payment is checked for acceptance, not matched to a bank statement line.
- The comparison ignores distributions posted by the waterfall workflow in the same book.
- The hard-close unit register preview expects redemptions settled straight to cash. It reports one
  posted through a payable as unmatched.

---
title: Approval by one person
status: active
owner: core-team
reviewed: 2026-12-30
---

# Approval by one person

A ledger book normally needs two people: one prepares and another approves. When one person runs a book, an
administrator can let that person do both. Every step they approve for themselves is labeled "Self-attested, not
independently reviewed".

## Turn it on

1. Open **Accounting → Close** and select **Review approval setting**.
2. Select the book. The page says whether a second person must approve.
3. Write the reason for the change and select **Let one person approve**.

The setting is off for every book until someone does this. It belongs to one book. Each change keeps the
person, the time and the reason, and none can be edited or deleted. The setting needs the PostgreSQL ledger.

## What one person may then do

| Step | Without the setting | With the setting |
| --- | --- | --- |
| Statement rules and exclusions | Someone else approves | You approve, labeled |
| Statement journals, their corrections and the closing entries | Someone else approves and posts | You approve and post, labeled |
| Close checklist sign-offs and late adjustments | Someone else signs | One labeled sign-off is enough |
| Monthly close approval | A second reviewer decides | You submit and decide, labeled |
| Report package certification | Someone else certifies | You certify, labeled |
| Reopen a closed month | Incident, approval reference and evidence | A written reason, labeled |

Preparing and approving stay separate steps, and both are recorded. The setting approves nothing by itself, gives
no one a permission they lack, and does not skip a close check.

These still need a second person: journals someone typed by hand, asset accounting, intercompany entries,
consolidation, private-capital entries, waived critical breaks and Security Master changes. The desktop client also keeps
asking for a second person.

When a submitted close names someone else as reviewer, only that person can decide it. Open **Reassign reviewer** on the
approval, enter your own operator ID under **Independent reviewer operator ID** with the reason, then approve.

## Where the label appears

The label stays with the step. It shows in the statement decision history, the journal, the close sign-offs, the
approval receipt, the published close package, exported report packages and the [tax record](./tax-record.md).

## Reopen a closed month

1. Open the close package for the month and select **Reopen period**.
2. Write why the month needs to be reopened, then select **Confirm reopen period**.

The closing entries are reversed as drafts that you approve and post. Close the month again after the correction.

## Go back to two people

Select **Require a second person** and write the reason. Later steps need another person again. Steps already taken
keep their labels and stay valid.

If the page says the setting changed, someone changed it after you opened it. Select **Refresh setting** and check it.

# Size borrower repayments from a project forecast

Copy [forecast.json](forecast.json) and edit the dated cash available for debt service, also called CFADS.
Give each forecast revision a distinct source label. Keep the original file. Run from the repository root
with the .NET 10 SDK. Build separately so compiler output stays out of the JSON files.

```bash
dotnet build docs/examples/debt-service/Sculpt.cs
dotnet run --no-build --file docs/examples/debt-service/Sculpt.cs -- docs/examples/debt-service/forecast.json > study.json
dotnet run --no-build --file docs/examples/debt-service/Sculpt.cs -- docs/examples/debt-service/forecast.json --definition > loan.json
```

Check the exit status before using either file. Exit 1 means file, argument or JSON failure.
Exit 2 means no feasible proposal was released. Read the diagnostic on standard error.
Choose a new output name each time because shell redirection overwrites a file even on failure.

The study includes the request, preview, signed borrower cash flows, engine evidence, coverage and
period comparison against equal principal. Save the study with the repository commit. To repeat,
save its `request` object as a separate JSON file and run the same version. The definition alone
is an ordinary schema 1 [arrangement](../../domain/financial-arrangement-builder.md) with explicit principal
installments. Reopen it with the builder for further analysis. It omits the cash forecast and sizing
rationale. Local files are editable and unauthenticated. Changing a forecast creates a new design,
without registering or amending any financial record.

## Profile and limits

Choose `fixed-30-360-v1` only for a single fully funded borrower loan. Supply every field in the example.
The currency is USD, EUR or GBP throughout. Use positive principal, a fixed fee per payment (zero if none)
and nonnegative period cash amounts, all in currency units with up to two decimal places and at most
one trillion each. State the annual rate in percent (6 means 6%) from 0 through 100 and the target debt
service coverage ratio as a multiple from 1 through 100, each with up to six decimal places.
Use JSON numbers. Unknown and duplicate fields fail.

Use 2 to 60 full periods of 1, 3, 6 or 12 months, starting on the first of the month, with unadjusted
payments on the first and 30/360 simple interest on opening principal. Supply one ordered forecast
per payment, before debt service. Downside cash cannot exceed base cash. No cash carries forward.
No holidays, stubs, refinancing, reserves, floating rates, optional rights, tax or default model apply.

For each interim date, divide available cash by target coverage, deduct the builder's interest and fee,
then round the remaining principal capacity down to cents. Reprice with that installment and the
remaining balance due at maturity. Interest retains the engine’s eight-decimal precision. The engine multiplies by the decimal year fraction first. A monthly fraction is 0.0833333333333333333333333333, which can put an exact half-way result just below a rounding boundary. An interim
capacity large enough to retire the loan requires a new term or target. At maturity repay the entire
balance. Insufficient coverage of charges or final service blocks the proposal. Repeated previews
bound this design to short schedules. The equal-principal benchmark uses the native engine's precision
and need not be feasible under the forecast.

## Read the example

| Due | Opening | Interest | Fee | Principal | Service | Base cash | Downside cash |
|---|---:|---:|---:|---:|---:|---:|---:|
| 2027-01-01 | 100,000 | 6,000 | 100 | 20,000 | 26,100 | 32,625 | 30,000 |
| 2028-01-01 | 80,000 | 4,800 | 100 | 80,000 | 84,900 | 106,125 | 84,899 |

Both periods meet 1.25×. The design costs 1,800 more interest than equal principal because 30,000
more remains outstanding in year two. Downside analysis holds the scheduled payments fixed.
Target headroom is cash less target times service. Cash shortfall is the positive part of service
less cash. Year one misses target by 2,625 while still covering the payment. Year two falls 1 short
of the payment. With zero service the multiple is null and the budget test passes for nonnegative
cash. A missed target here has no legal effect. These results cannot establish fair value, confirmed
cash, accounting recognition, credit approval or transaction authority.

import { useState } from "react";
import { Link } from "react-router-dom";
import { DetailFields } from "@/components/meridian/detail-pane";
import { Button } from "@/components/ui/button";
import { Callout } from "@/components/ui/callout";
import { Checkbox } from "@/components/ui/checkbox";
import { FormRow } from "@/components/ui/form";
import { Select } from "@/components/ui/select";
import { StatusBanner } from "@/components/ui/status-banner";
import { useRequestLifecycle } from "@/hooks/use-request-lifecycle";
import { describeApiError, isApiError } from "@/lib/api-errors";
import {
  getBrokerageSyncStatus,
  isDefiniteRefusal,
  linkBrokerageAccount,
  linkedAccountId,
  loadBrokerageLinkOptions,
  runBrokerageSync,
  type BrokerageAccountLink,
  type BrokerageLinkOptions,
  type LinkableBrokerAccount,
  type LinkableFundAccount
} from "@/lib/api/brokerage-link.api";
import { formatTimestamp, pluralizeCount } from "@/lib/format";
import { snapshotBroker } from "@/lib/provider-credential-scope";
import { BrokerageSyncNow, BrokerageSyncOutcome, BrokerEnvironmentBadge, brokerEnvironment, describeSyncFailure } from "@/screens/portfolio-screen.brokerage-sync-run";
import type { WorkstationBrokerageSyncStatus } from "@/types";

type SyncStatus = WorkstationBrokerageSyncStatus;
type Problem = { title: string; detail: string };

/** Permission name as the host writes it. */
const UNLINKED_ACCOUNTS_PERMISSION = "AdminMaintenance";

const brokerKey = (account: LinkableBrokerAccount) =>
  JSON.stringify([account.providerId, account.connectionId ?? null, account.accountId]);

const fundLabel = (account: LinkableFundAccount) => `${account.displayName} (${account.accountCode})`;

/** Without a link id or a sync, the host is only guessing a broker account from the fund account's own details. */
const hasSavedLink = (status: SyncStatus | undefined) =>
  !!status?.isLinked && (!!status.linkId || !!status.lastAttemptedSyncAt);

const linkIdentity = (status: SyncStatus | undefined) => status && hasSavedLink(status)
  ? JSON.stringify([status.linkId ?? null, status.providerId, status.externalAccountId, status.environment ?? null]) : null;

const describeLink = (status: SyncStatus) =>
  `${status.providerId} account ${status.externalAccountId} · ${brokerEnvironment(status.environment).label}`;

/** A link under any name the broker uses is a link to this account, even one the connection does not use. */
function namesBrokerAccount(status: SyncStatus | undefined, account: LinkableBrokerAccount) {
  if (!status?.isLinked || status.providerId?.toLowerCase() !== account.providerId.toLowerCase()
    || ![linkedAccountId(account), ...account.accountIds ?? []].some(name => name === status.externalAccountId)) return false;
  const [linked, chosen] = [brokerEnvironment(status.environment), brokerEnvironment(account.environment)];
  // Two unlike environments are two accounts. An unknown one could be either, so it still warns.
  return linked.kind === "unknown" || chosen.kind === "unknown" || linked.label === chosen.label;
}

/** What the host reports for a link it has just saved. Without it the page would still call the fund account unlinked. */
const unsyncedStatus = (saved: BrokerageAccountLink): SyncStatus => ({
  fundAccountId: saved.fundAccountId, providerId: saved.providerId, externalAccountId: saved.externalAccountId,
  linkId: saved.linkId ?? null, environment: saved.environment ?? null, health: "Stale", isLinked: true, isStale: true,
  lastAttemptedSyncAt: null, lastSuccessfulSyncAt: null, lastError: null, positionCount: 0, openOrderCount: 0, fillCount: 0,
  cashTransactionCount: 0, securityMissingCount: 0, warnings: []
});

function EmptyAccounts({ options }: { options: BrokerageLinkOptions }) {
  if (options.fundAccounts.length === 0) {
    return <StatusBanner tone="warning" role="status" title="No active fund account to link to"
      detail="Create or reactivate a fund account in Accounting first." />;
  }
  return options.seesUnlinkedAccounts === false
    ? <StatusBanner tone="warning" role="status" title="You cannot see unlinked broker accounts"
      detail={`Only an operator with ${UNLINKED_ACCOUNTS_PERMISSION} sees broker accounts that are not linked yet. An empty list here does not mean the broker has none.`} />
    : <StatusBanner tone="warning" role="status" title="No broker account was returned"
      detail="The host lists accounts only from connections that signed in. Test the connection in Settings, then list the accounts again." />;
}

/**
 * Links one broker account to one fund account and runs the first sync. Listing contacts the
 * brokers, so it starts only when asked. The link is sent once and never repeated automatically.
 */
export function BrokerageLinkFlow({ onSynced }: { onSynced?: () => void | Promise<unknown> }) {
  const listing = useRequestLifecycle({ operation: "List accounts" });
  const command = useRequestLifecycle({ operation: "Link broker account" });
  const [options, setOptions] = useState<BrokerageLinkOptions | null>(null);
  const [broker, setBroker] = useState("");
  const [fund, setFund] = useState("");
  const [accepted, setAccepted] = useState(false);
  const [link, setLink] = useState<BrokerageAccountLink | null>(null);
  const [result, setResult] = useState<SyncStatus | null>(null);
  const [problem, setProblem] = useState<Problem | null>(null);
  const [listAgain, setListAgain] = useState(false);

  const account = options?.brokerAccounts.find(candidate => brokerKey(candidate) === broker);
  const fundAccount = options?.fundAccounts.find(candidate => candidate.accountId === fund);
  const status = options?.statuses[fund];
  const environment = brokerEnvironment(account?.environment);
  const uncheckedCount = options ? options.fundAccounts.filter(candidate => !options.statuses[candidate.accountId]).length : 0;
  const alreadyThisLink = !!account && hasSavedLink(status) && namesBrokerAccount(status, account);
  const risks = !options || !account || !fundAccount ? [] : [
    ...options.fundAccounts
      .filter(candidate => candidate.accountId !== fund && namesBrokerAccount(options.statuses[candidate.accountId], account))
      .map(other => snapshotBroker(account.providerId)
        ? `This comparison is already linked to ${fundLabel(other)}. Linking it again will repeat the same holdings.`
        : `This broker account is already linked to ${fundLabel(other)}. Linking it twice can count the same money twice.`),
    ...status && hasSavedLink(status) ? [
      snapshotBroker(account.providerId)
        ? `This comparison will replace ${describeLink(status)} on ${fundLabel(fundAccount)}. Updates to that link will stop. To keep it active, choose a separate fund account.`
        : `${fundLabel(fundAccount)} is already linked to ${describeLink(status)}. A new link starts a new activity history. The earlier history is kept but no longer added to.`
    ] : [],
    ...uncheckedCount > 0 ? [`Existing links could not be checked for ${pluralizeCount(uncheckedCount, "fund account")}.`] : [],
    ...environment.kind === "unknown" ? ["The host does not say whether this account is paper or live. Check the environment after linking, before you sync."] : []
  ];
  const busy = command.status.inFlight;
  const blocked = !account || !fundAccount || busy || listAgain || (risks.length > 0 && !accepted);

  function clearOutcome() {
    setAccepted(false);
    setLink(null);
    setResult(null);
    setProblem(null);
  }

  async function list() {
    const token = listing.start({ busyMode: "drop" });
    if (!token) return;
    setOptions(null);
    clearOutcome();
    try {
      const value = await loadBrokerageLinkOptions(token.signal);
      if (!token.safeSetState(setOptions, value)) return;
      setListAgain(false);
      setBroker(current => value.brokerAccounts.some(item => brokerKey(item) === current) ? current
        : value.brokerAccounts.length === 1 ? brokerKey(value.brokerAccounts[0]) : "");
      setFund(current => value.fundAccounts.some(item => item.accountId === current) ? current
        : value.fundAccounts.length === 1 ? value.fundAccounts[0].accountId : "");
      listing.succeed(token);
    } catch (error) {
      if (token.isCurrent()) listing.fail(token, error);
    }
  }

  async function sync(saved: BrokerageAccountLink) {
    setProblem(null);
    const token = command.start({ busyMode: "supersede" });
    if (!token) return;
    try {
      const value = await runBrokerageSync(saved.fundAccountId);
      if (value.fundAccountId !== saved.fundAccountId || (value.linkId ?? null) !== (saved.linkId ?? null)) {
        token.safeSetState(setProblem, () => ({ title: "The sync answered for a different link", detail: "The link changed while this ran. List the accounts again to see the current link." }));
        token.safeSetState(setListAgain, true);
      } else {
        token.safeSetState(setResult, value);
        token.safeSetState(setOptions, current => current && { ...current, statuses: { ...current.statuses, [value.fundAccountId]: value } });
      }
      command.succeed(token);
      void onSynced?.();
    } catch (error) {
      token.safeSetState(setProblem, () => ({ title: "The link is saved, but the first sync did not complete", detail: describeSyncFailure(error) }));
      command.fail(token, error);
    }
  }

  async function submit() {
    if (!account || !fundAccount || blocked) return;
    const token = command.start({ busyMode: "drop" });
    if (!token) return;
    setLink(null);
    setResult(null);
    setProblem(null);
    const stop = (title: string, detail: string, relist = false) => {
      token.safeSetState(setProblem, () => ({ title, detail }));
      if (relist) token.safeSetState(setListAgain, true);
      command.succeed(token);
    };

    // The page may have been open a while. Never replace a link the operator was not shown.
    try {
      const current = await getBrokerageSyncStatus(fundAccount.accountId, token.signal);
      if (status && linkIdentity(current) !== linkIdentity(status)) {
        stop("The fund account's link changed since you listed the accounts", "Nothing was linked. List the accounts again and review the current link.", true);
        return;
      }
    } catch {
      if (status) {
        stop("The current link could not be checked", "Nothing was linked. Try again when the host answers.");
        return;
      }
    }
    if (!token.isCurrent()) return;

    let saved: BrokerageAccountLink;
    try {
      saved = await linkBrokerageAccount(fundAccount.accountId, account);
    } catch (error) {
      if (!isDefiniteRefusal(error)) {
        stop("The link outcome is not known", "It may have been saved. List the accounts again to see the current link before you try once more.", true);
      } else if (isApiError(error) && error.status === 403) {
        stop("You may not link this fund account", "Linking needs ViewTrades, ExecuteTrades or ManageOrders on the account, and AdminMaintenance or ManageDirectLending. Nothing was linked.");
      } else {
        stop("The host refused the link", `${describeApiError(error, "The request was refused.").summary} Nothing was linked.`);
      }
      return;
    }
    if (!token.safeSetState(setLink, saved)) return;
    token.safeSetState(setOptions, current => current && {
      ...current, statuses: { ...current.statuses, [fundAccount.accountId]: unsyncedStatus(saved) }
    });
    // The saved link must be the account and environment that were reviewed. Otherwise stop before reading it.
    const savedEnvironment = brokerEnvironment(saved.environment);
    if (saved.externalAccountId !== linkedAccountId(account) || (environment.kind !== "unknown" && savedEnvironment.label !== environment.label)) {
      stop("The saved link differs from what you reviewed", `The host saved ${saved.providerId} account ${saved.externalAccountId} · ${savedEnvironment.label}. It was not synced. Check it before you sync.`);
      return;
    }
    if (environment.kind === "unknown") {
      command.succeed(token);
      return;
    }
    await sync(saved);
  }

  const chosen = account && fundAccount;
  return (
    <section className="space-y-3 text-sm" aria-label="Link a broker account">
      <div className="flex flex-wrap items-center gap-2">
        <Button type="button" size="sm" variant="outline" onClick={() => void list()} disabled={listing.status.inFlight || busy}>
          {options ? "List accounts again" : "Link a broker account"}
        </Button>
        <p className="text-muted-foreground">Lists accounts from each signed-in broker, then links one to a fund account.</p>
      </div>
      {listing.status.inFlight ? <p role="status">Listing broker and fund accounts…</p> : null}
      {listing.status.error ? <StatusBanner tone="danger" role="alert" title="Accounts could not be listed" detail={listing.status.error} /> : null}
      {options?.missingPermission ? <StatusBanner tone="warning" role="status" title="You do not have permission to link accounts"
        detail={`Your account is missing ${options.missingPermission}.`} /> : null}

      {options && !options.missingPermission ? options.brokerAccounts.length === 0 || options.fundAccounts.length === 0 ? <EmptyAccounts options={options} /> : (
        <div className="space-y-4 rounded-md border border-border/70 p-3">
          {options.seesUnlinkedAccounts === false ? (
            <Callout tone="info" title="Only linked broker accounts are listed">
              Seeing accounts that are not linked yet needs the {UNLINKED_ACCOUNTS_PERMISSION} permission.
            </Callout>
          ) : null}
          <div className="grid gap-3 md:grid-cols-2 md:items-start">
            <FormRow label="1. Broker account" labelFor="brokerage-link-broker" hint="A broker that did not answer is missing from this list.">
              <Select id="brokerage-link-broker" value={broker} disabled={busy} placeholder="Choose a broker account"
                onChange={event => { setBroker(event.target.value); clearOutcome(); }}>
                {options.brokerAccounts.map(item => (
                  <option key={brokerKey(item)} value={brokerKey(item)}>
                    {`${brokerEnvironment(item.environment).label} · ${item.providerId} · ${item.displayName} · ${item.accountId}${item.connectionId ? ` · ${item.connectionId}` : ""}`}
                  </option>
                ))}
              </Select>
            </FormRow>
            <FormRow label="2. Fund account" labelFor="brokerage-link-fund">
              <Select id="brokerage-link-fund" value={fund} disabled={busy} placeholder="Choose a fund account"
                onChange={event => { setFund(event.target.value); clearOutcome(); }}>
                {options.fundAccounts.map(item => {
                  const itemStatus = options.statuses[item.accountId];
                  return (
                    <option key={item.accountId} value={item.accountId}>
                      {`${fundLabel(item)} · ${!itemStatus ? "link not checked" : hasSavedLink(itemStatus) ? `linked to ${itemStatus.externalAccountId}` : "not linked"}`}
                    </option>
                  );
                })}
              </Select>
            </FormRow>
          </div>

          {chosen ? (
            <div className="space-y-3" role="group" aria-label="Review the link">
              <div className="flex flex-wrap items-center gap-2">
                <h4 className="font-medium">3. Review and link</h4>
                <BrokerEnvironmentBadge environment={account.environment} />
              </div>
              {snapshotBroker(account.providerId) ? <Callout tone="info" title="Read-only comparison">
                This link reads balances and positions. It supplies no transactions, accounting totals or trading authority.
              </Callout> : null}
              {environment.kind === "live" ? (
                <p className="rounded-md border border-live-env/35 bg-live-env/10 px-3 py-2 font-medium text-live-env">This is a live, real-money account. The sync only reads it.</p>
              ) : null}
              <DetailFields columns="auto" label="Link to be saved" fields={[
                { label: "Broker account", value: `${account.providerId} · ${account.displayName} · ${account.accountId}` },
                ...linkedAccountId(account) === account.accountId ? [] : [{ label: "Saved under", value: `${linkedAccountId(account)}, the name the connection uses` }],
                { label: "Connection", value: account.connectionId ?? "Host's own sign-in" },
                { label: "Environment", value: environment.label },
                { label: "Fund account", value: fundLabel(fundAccount) },
                { label: "Broker sign-in", value: `Accepted ${formatTimestamp(account.retrievedAt)}` },
                { label: "Account access", value: `Listed by the broker · ${account.status || "status not reported"}` }
              ]} />
              {link || !alreadyThisLink || !status ? null : (
                <div className="space-y-2">
                  <p>These two are already linked. To refresh the data, sync the existing link instead of linking again.</p>
                  {account.configuredAccountId && status.externalAccountId !== account.configuredAccountId ? (
                    <p>The existing link uses another name for this account, {status.externalAccountId}. If its sync is refused, link again to save it as {account.configuredAccountId}.</p>
                  ) : null}
                  <BrokerageSyncNow key={fund} fundAccountId={fund} accountLabel={fundLabel(fundAccount)} environment={status.environment} onSynced={onSynced} />
                </div>
              )}
              {link || risks.length === 0 ? null : (
                <div className="space-y-2 rounded-md border border-warning/35 bg-warning/10 px-3 py-2.5" role="group" aria-label="Confirm before linking">
                  <ul className="list-disc space-y-1 pl-5">
                    {risks.map(risk => <li key={risk}>{risk}</li>)}
                  </ul>
                  <Checkbox checked={accepted} disabled={busy} onCheckedChange={setAccepted} label="I have read this and want to save the link" />
                </div>
              )}
              {link ? null : (
                <Button type="button" onClick={() => void submit()} disabled={blocked} variant={hasSavedLink(status) ? "destructive" : "default"}>
                  {busy ? "Linking…" : `${hasSavedLink(status) ? "Replace link with" : "Link"} ${environment.kind === "unknown" ? "account" : `${environment.label} account and sync`}`}
                </Button>
              )}
            </div>
          ) : null}

          {link ? (
            <StatusBanner tone="info" role="status" title={`Link saved · ${brokerEnvironment(link.environment).label}`}
              detail={`${link.providerId} account ${link.externalAccountId} is linked to ${fundAccount ? fundLabel(fundAccount) : link.fundAccountId}.`} />
          ) : null}
          {link && busy ? <p role="status">Running the first sync. This can take a minute.</p> : null}
          {problem ? <StatusBanner tone="danger" role="alert" title={problem.title} detail={problem.detail} /> : null}
          {link && !busy && !result && !listAgain ? (
            <div className="space-y-2">
              <p>The account is linked. Check the environment above, then sync.</p>
              <Button type="button" onClick={() => void sync(link)}>Run first sync</Button>
            </div>
          ) : null}
          {result ? <>
            <BrokerageSyncOutcome status={result} listedAt={account?.retrievedAt} />
            <Link className="underline underline-offset-4"
              to={`/portfolio/brokerage-sync?${new URLSearchParams({ fundAccountId: result.fundAccountId, positionProvider: result.providerId ?? "" })}`}>
              Open this account
            </Link>
          </> : null}
        </div>
      ) : null}
    </section>
  );
}

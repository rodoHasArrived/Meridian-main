import { useId, useRef, useState } from "react";
import { Button } from "@/components/ui/button";
import { Card, CardContent, CardDescription, CardHeader, CardTitle } from "@/components/ui/card";
import { Input } from "@/components/ui/input";
import { ApiError } from "@/lib/api-errors";
import { getTreasuryReview } from "@/lib/api/treasury-review.api";
import { useFundScopeNarrowingContext } from "@/lib/operating-scope/fund-scope-context";
import { useEvidence, when, secondary, type ReviewProps } from "./treasury-review.shared";
import { BorrowingReview } from "./treasury-review.facilities";
import { AccountReview, InstitutionReview } from "./treasury-review.accounts";
import { PledgeReview, FundingReview } from "./treasury-review.calendar";

const sections = {
  "Outside borrowing": BorrowingReview,
  "Cash and margin": AccountReview,
  "Pledged holdings": PledgeReview,
  "Institutions": InstitutionReview,
  "Funding calendar": FundingReview
};

export default function TreasuryReview({ defaultFundProfileId }: { defaultFundProfileId?: string | null }) {
  const scope = useFundScopeNarrowingContext();
  return <ReviewSelection key={JSON.stringify([scope?.entityId, scope?.fundId, defaultFundProfileId])}
    initial={defaultFundProfileId ?? ""} />;
}

function ReviewSelection({ initial }: { initial: string }) {
  const [profile, setProfile] = useState(initial);
  const [opened, setOpened] = useState(false);
  const profileId = profile.trim();
  const hintId = useId();
  const describedBy = profileId ? undefined : hintId;
  const hint = "Enter a fund profile ID to review treasury.";
  return <Card id="treasury-review" className="min-w-0">
    <CardHeader>
      <CardTitle>Fund treasury</CardTitle>
      <CardDescription>Review cash, borrowing, pledged holdings and funding dates for one fund profile. Amounts stay in their original currency.</CardDescription>
    </CardHeader>
    <CardContent className="grid min-w-0 gap-3 text-xs">
      {!opened ? <form className="flex flex-wrap items-end gap-2" onSubmit={event => {
        event.preventDefault();
        if (profileId) { setProfile(profileId); setOpened(true); }
      }}>
        <label className="grid min-w-60 gap-1">Fund profile ID
          <Input value={profile} required aria-describedby={describedBy} onChange={e => setProfile(e.target.value)} />
        </label>
        <Button type="submit" disabled={!profileId} disabledReason={hint} aria-describedby={describedBy}>
          Review treasury
        </Button>
        {!profileId && <p id={hintId} className="basis-full text-muted-foreground">{hint}</p>}
      </form> : <ReviewSession profile={profile} close={() => setOpened(false)} />}
    </CardContent>
  </Card>;
}

function ReviewSession({ profile, close }: { profile: string; close: () => void }) {
  const [section, setSection] = useState<keyof typeof sections>("Outside borrowing");
  const [revision, setRevision] = useState(0);
  const [busy, setBusy] = useState(false);
  const [notice, setNotice] = useState("");
  const [failure, setFailure] = useState("");
  const [locked, setLocked] = useState(false);
  const status = useRef<HTMLDivElement>(null);
  const writing = useRef(false);
  const refresh = () => {
    setRevision(value => value + 1);
    setLocked(false);
    setFailure("");
  };
  const save: ReviewProps["save"] = (id, request, success) => {
    if (writing.current || locked) return;
    writing.current = true;
    setBusy(true);
    setNotice("");
    setFailure("");
    void (async () => {
      try {
        const receipt = await request();
        if (receipt.id !== id) throw new Error("The receipt does not match the submission.");
        setNotice(success + (receipt.warning ? " " + receipt.warning : ""));
        refresh();
      } catch (reason) {
        const rejected = reason instanceof ApiError && [400, 401, 403, 404, 409, 422, 429].includes(reason.status);
        setFailure(rejected ? reason.message : "Save unconfirmed. Refresh and check the history before submitting again. Reference " + id);
        setLocked(!rejected || reason.status === 401 || reason.status === 403);
      } finally {
        writing.current = false;
        setBusy(false);
        status.current?.focus();
      }
    })();
  };
  return <>
    <div className="flex flex-wrap items-center gap-2">
      <strong className="mr-auto break-all">Fund profile · {profile}</strong>
      <Button variant="outline" size="sm" disabled={busy} onClick={() => { setNotice(""); refresh(); }}>Refresh treasury</Button>
      <Button variant="outline" size="sm" disabled={busy} onClick={close}>Close review</Button>
    </div>
    <div ref={status} tabIndex={-1} className="scroll-mt-24 empty:hidden">
      {busy && <p role="status">Saving observation…</p>}
      {notice && <p role="status">{notice}</p>}
      {failure && <p role="alert" className="text-danger">{failure}</p>}
    </div>
    {!locked && <fieldset disabled={busy} className="grid min-w-0 gap-3">
      <legend className="sr-only">Treasury review</legend>
      <div className="flex flex-wrap gap-1" role="group" aria-label="Treasury sections">
        {(Object.keys(sections) as Array<keyof typeof sections>).map(name =>
          <Button key={name} size="sm" aria-pressed={section === name} variant={section === name ? "default" : "outline"}
            onClick={() => { setSection(name); setFailure(""); setNotice(""); }}>{name}</Button>)}
      </div>
      <ReviewContent key={revision} profile={profile} section={section} save={save} />
    </fieldset>}
  </>;
}

function ReviewContent({ profile, section, save }: { profile: string; section: keyof typeof sections; save: ReviewProps["save"] }) {
  const read = useEvidence(signal => getTreasuryReview(profile, signal));
  if (read.state === "loading") return <p role="status">Reading accounts and facilities…</p>;
  if (read.state === "error") return <p role="alert">Treasury unavailable. {read.message}</p>;
  const data = read.value;
  const Panel = sections[section];
  return <>
    <div className={secondary}>Read {when(data.generatedAt)} · Observations only. No journals, transfers or order changes.</div>
    {data.notes.length > 0 && <ul className="grid list-disc gap-1 pl-4">{data.notes.map((note, i) => <li key={i}>{note}</li>)}</ul>}
    <Panel data={data} save={save} />
  </>;
}

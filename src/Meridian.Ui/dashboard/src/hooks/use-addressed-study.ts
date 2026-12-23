import { useCallback, useEffect, useRef, useState } from "react";
import { useSearchParams } from "react-router-dom";

export type ParsedStudy<TRequest> = { ok: true; request: TRequest } | { ok: false; problems: string[] };

/** How a study keeps its inputs in the address and asks the host. Pass one constant object. */
export interface AddressedStudy<TForm, TRequest, TResult> {
  empty: TForm;
  /** The form an address names, or null when it names none. */
  read: (params: URLSearchParams) => TForm | null;
  write: (params: URLSearchParams, form: TForm) => URLSearchParams;
  parse: (form: TForm) => ParsedStudy<TRequest>;
  send: (request: TRequest, fundAccountId: string | null, options: { signal: AbortSignal }) => Promise<TResult>;
}

/**
 * Runs a read-only portfolio study whose inputs live in the address, so it can be reopened. A
 * newer run, another account or leaving the page cancels the one in flight. A study that is not
 * `shown` drops figures that no longer apply but asks the host for nothing until it is.
 */
export function useAddressedStudy<TForm, TRequest, TResult>(study: AddressedStudy<TForm, TRequest, TResult>, shown = true) {
  const [searchParams, setSearchParams] = useSearchParams();
  const fundAccountId = searchParams.get("fundAccountId") ?? searchParams.get("accountId");
  const [form, setForm] = useState<TForm>(() => study.read(searchParams) ?? study.empty);
  const [problems, setProblems] = useState<string[]>([]);
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState<unknown>(null);
  const [result, setResult] = useState<{ value: TResult; form: TForm } | null>(null);
  const request = useRef<AbortController | null>(null);

  const run = useCallback((next: TForm) => {
    request.current?.abort();
    setError(null);
    const parsed = study.parse(next);
    if (parsed.ok === false) {
      setProblems(parsed.problems);
      setResult(null);
      setBusy(false);
      return false;
    }
    setProblems([]);
    setBusy(true);
    const controller = new AbortController();
    request.current = controller;
    study.send(parsed.request, fundAccountId, { signal: controller.signal })
      .then(value => {
        if (controller.signal.aborted) return;
        setResult({ value, form: next });
        setBusy(false);
      })
      .catch(cause => {
        if (controller.signal.aborted) return;
        setResult(null);
        setError(cause);
        setBusy(false);
      });
    return true;
  }, [fundAccountId, study]);

  // Open the study an address names, again when navigation names another, and again when the account
  // changes: figures for one account must not stay on screen under another. A study started here
  // writes its own address, which must not start it twice.
  const asked = study.read(searchParams);
  const askedKey = asked ? JSON.stringify(asked) : "";
  const started = useRef<{ key: string; run: typeof run } | null>(null);
  useEffect(() => {
    if (started.current?.key === askedKey && started.current.run === run) return;
    if (!shown && started.current === null) return;
    started.current = shown ? { key: askedKey, run } : null;
    request.current?.abort();
    setResult(null);
    setError(null);
    setProblems([]);
    setBusy(false);
    const next = askedKey ? JSON.parse(askedKey) as TForm : null;
    setForm(next ?? study.empty);
    if (next && shown) run(next);
  }, [askedKey, run, shown, study]);
  useEffect(() => () => {
    request.current?.abort();
    started.current = null;
  }, []);

  function start(next: TForm) {
    setForm(next);
    if (!run(next)) return;
    const address = study.write(searchParams, next);
    started.current = { key: JSON.stringify(study.read(address)), run };
    setSearchParams(address, { replace: true, preventScrollReset: true });
  }

  return {
    form, setForm, problems, busy, error, result, start,
    /** The figures on screen belong to earlier inputs. */
    edited: result !== null && JSON.stringify(result.form) !== JSON.stringify(form)
  };
}

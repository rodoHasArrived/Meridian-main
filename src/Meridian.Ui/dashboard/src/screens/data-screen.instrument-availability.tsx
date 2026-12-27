import { Link } from "react-router-dom";
import { Card, CardContent, CardDescription, CardHeader, CardTitle } from "@/components/ui/card";
import { PanelReload } from "@/components/ui/panel-reload";
import { Select } from "@/components/ui/select";
import { StatusBanner } from "@/components/ui/status-banner";
import { StatusBadge } from "@/design-system/status";
import type { InstrumentAvailabilityViewModel } from "./data-screen.instrument-availability.view-model";

/**
 * "What works here now": for one instrument type, each data workflow's availability in this
 * installation, joining declared provider support with provider readiness. Sits beside the
 * capability matrix, which shows declared support only.
 */
export function InstrumentAvailabilityRegion({ panel, instrumentTypes }: { panel: InstrumentAvailabilityViewModel; instrumentTypes: readonly string[] }) {
  const options = panel.model?.knownInstrumentTypes.length ? panel.model.knownInstrumentTypes : instrumentTypes;
  return (
    <section aria-labelledby="instrument-availability-title" className="workspace-region instrument-availability-region">
      <Card>
        <CardHeader className="flex flex-row flex-wrap items-start justify-between gap-3">
          <div>
            <CardTitle id="instrument-availability-title">What works here now</CardTitle>
            <CardDescription>
              Each data workflow for one instrument type: whether a provider is usable in this installation, not only declared.
              {panel.model ? ` ${panel.model.summary}` : null}
            </CardDescription>
          </div>
          <div className="flex items-center gap-2">
            <Select aria-label="Instrument type" value={panel.instrumentType} onChange={(event) => panel.setInstrumentType(event.target.value)}>
              {(options.includes(panel.instrumentType) ? options : [panel.instrumentType, ...options]).map((type) => (
                <option key={type} value={type}>{type}</option>
              ))}
            </Select>
            <PanelReload reload={panel.refresh} failed={Boolean(panel.error)} busy={panel.loading} what="instrument availability" />
          </div>
        </CardHeader>
        <CardContent>
          {panel.error ? (
            <StatusBanner tone="danger" title="Instrument availability unavailable" detail={panel.error} />
          ) : !panel.model ? (
            <p className="text-sm text-muted-foreground" role="status">Loading instrument availability…</p>
          ) : (
            <div className="grid gap-3">
              <ul className="grid gap-2" aria-label={`${panel.model.instrumentType} workflow availability`}>
                {panel.model.rows.map((row) => (
                  <li key={row.workflow} className="grid gap-1 rounded border border-border p-2" data-workflow={row.workflow} data-state={row.state}>
                    <div className="flex flex-wrap items-center gap-2">
                      <span className="font-semibold">{row.label}</span>
                      <StatusBadge status={row.severity} label={row.stateLabel} dot={false} />
                    </div>
                    <p className="text-sm">{row.detail}</p>
                    <p className="text-xs text-muted-foreground">{row.providersText}</p>
                    {row.action ? (
                      <p className="text-xs">
                        {row.action.href ? <Link to={row.action.href}>{row.action.label}</Link> : row.action.label}
                      </p>
                    ) : null}
                  </li>
                ))}
              </ul>
              {panel.model.backtesting.length > 0 ? (
                <div className="grid gap-2">
                  <h4 className="text-sm font-semibold">Backtests that can price it</h4>
                  <ul className="grid gap-2" aria-label={`${panel.model.instrumentType} backtest support`}>
                    {panel.model.backtesting.map((row) => (
                      <li key={row.path} className="grid gap-1 rounded border border-border p-2" data-backtest-path={row.path} data-state={row.state}>
                        <div className="flex flex-wrap items-center gap-2">
                          <span className="font-semibold">{row.label}</span>
                          <StatusBadge status={row.severity} label={row.stateLabel} dot={false} />
                        </div>
                        <p className="text-sm">{row.reason}</p>
                      </li>
                    ))}
                  </ul>
                </div>
              ) : null}
              <ul className="grid gap-1 text-xs text-muted-foreground" aria-label="Limitations">
                {panel.model.limitations.map((limitation) => <li key={limitation}>{limitation}</li>)}
              </ul>
            </div>
          )}
        </CardContent>
      </Card>
    </section>
  );
}

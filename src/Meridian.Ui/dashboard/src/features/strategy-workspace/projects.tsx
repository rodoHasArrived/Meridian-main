import { useState } from "react";
import { Link } from "react-router-dom";
import { Button } from "@/components/ui/button";
import { Input } from "@/components/ui/input";
import { Select } from "@/components/ui/select";
import { TextArea } from "@/components/ui/text-area";
import { FormRow } from "@/components/ui/form";
import { createResearchProject, updateResearchProject } from "@/lib/api/research-projects.api";
import { verify } from "./resource";
import { useCommand } from "./command";
import { Failure, Stamp } from "./common";
import type { BuilderData } from "./builder-data";
import { useWorkspaceNavigation } from "./shell";
import { short, words } from "./library-model";
import { useReadOnly } from "./permissions";
import { experimentPatch } from "./navigation";
import type { ResearchProject } from "@/types";

export type ProjectDraft = { name: string; hypothesis: string; tags: string; base?: ResearchProject };

export function projectDraft(project?: ResearchProject): ProjectDraft {
  return { name: project?.name ?? "", hypothesis: project?.hypothesis ?? "", tags: project?.tags.join(", ") ?? "", base: project };
}

export function ProjectSwitcher({ data }: { data: BuilderData }) {
  const { project, linked, configurations, experiment } = data;
  const { change } = useWorkspaceNavigation();
  if (!linked.data?.length) return null;
  return <div className="strategy-toolbar strategy-switcher mt-2 text-sm">
    <label>Project <Select aria-label="Research project" value={project?.projectId ?? ""} onChange={e =>
      change({ projectId: e.target.value, experimentId: null, attemptId: null })}>
      {linked.data.map(p => <option key={p.projectId} value={p.projectId}>{p.name} · v{p.revision}{p.archived ? " · Archived" : ""}</option>)}
    </Select></label>
    <label>Experiment <Select aria-label="Active experiment" value={experiment?.experimentId ?? ""} onChange={e => {
      const row = configurations.data?.find(item => item.experimentId === e.target.value);
      change(row ? experimentPatch(row) : { experimentId: null, attemptId: null });
    }}>
      <option value="">No experiment</option>
      {configurations.data?.map(row => <option key={row.experimentId} value={row.experimentId}>
        {short(row.experimentId)} · {row.assumptions.from} – {row.assumptions.to}
      </option>)}
    </Select></label>
    {experiment && <span>Hypothesis v{experiment.projectRevision}</span>}
  </div>;
}

export function Projects({ data, draft, edit }: {
  data: BuilderData; draft?: ProjectDraft; edit: (draft?: ProjectDraft) => void;
}) {
  const { change, href } = useWorkspaceNavigation();
  const { id, project, linked, experiment, configurations } = data;
  const readOnly = useReadOnly() || data.retired || !linked.data;
  const [notice, setNotice] = useState("");
  const command = useCommand(JSON.stringify([id, project?.projectId]));
  function save() {
    if (!draft || readOnly) return;
    const { base } = draft;
    const input = { name: draft.name, hypothesis: draft.hypothesis,
      tags: draft.tags.split(",").map(tag => tag.trim()).filter(Boolean),
      description: base?.description, definitionIds: base?.definitionIds ?? [id] };
    void command.run(async signal => {
      const result = base ? await updateResearchProject(base.projectId, {
        expectedRevision: base.revision, project: input, baselineExperimentId: base.baselineExperimentId
      }, { signal }) : await createResearchProject(input, { signal });
      verify(result.projectId && result.definitionIds.includes(id) &&
        (base ? result.projectId === base.projectId && result.revision === base.revision + 1 : result.revision === 1));
      return result;
    }, result => {
      edit();
      setNotice("Saved " + result.name + " · v" + result.revision);
      change({ projectId: result.projectId, experimentId: null, attemptId: null });
      linked.refresh();
    });
  }
  return <div className="strategy-surface space-y-3 p-4 text-sm">
    <div className="strategy-toolbar"><h3 className="mr-auto">Research project</h3>
      {!readOnly && !draft && project && !project.archived && <Button variant="outline" size="sm" onClick={() => edit(projectDraft(project))}>Edit hypothesis</Button>}
      {!readOnly && !draft && <Button variant="outline" size="sm" onClick={() => edit(projectDraft())}>New project</Button>}
    </div>
    {notice && <p role="status">{notice}</p>}
    {project && <><p>{project.name} · v{project.revision} · Updated <Stamp value={project.updatedAt} /></p>
      <p>{project.hypothesis || "No hypothesis recorded."}</p>
      <p>Tags · {project.tags.join(", ") || "None"} · Baseline · {short(project.baselineExperimentId)}</p>
      {project.archived && <p>Archived project. Existing evidence remains available for inspection.</p>}</>}
    {draft && <form className="space-y-3" onSubmit={e => { e.preventDefault(); save(); }}>
      <fieldset className="space-y-2" disabled={command.pending}>
        <legend>{draft.base ? "Editing project v" + draft.base.revision : "New project for " + id}</legend>
        <FormRow label="Project name"><Input required maxLength={160} value={draft.name} onChange={e => edit({ ...draft, name: e.target.value })} /></FormRow>
        <FormRow label="Hypothesis"><TextArea rows={3} maxLength={4000} value={draft.hypothesis} onChange={e => edit({ ...draft, hypothesis: e.target.value })} /></FormRow>
        <FormRow label="Tags, separated by commas"><Input value={draft.tags} onChange={e => edit({ ...draft, tags: e.target.value })} /></FormRow>
        <div className="strategy-toolbar"><Button type="submit" busy={command.pending}>Save project</Button>
          <Button variant="outline" type="button" onClick={() => edit()}>Discard edits</Button></div>
      </fieldset>
      {command.error && <><Failure error={command.error} /><Button type="button" variant="outline" onClick={linked.refresh}>Read latest project</Button>
        <p>Your edits still reference the original project. Review the latest version and discard or copy your changes before editing it.</p></>}
    </form>}
    {linked.loading && <p role="status">Reading projects…</p>}
    {linked.data && !project && !draft && <p>{readOnly ? "No projects linked." : "Create a project to save a hypothesis and configure experiments."}</p>}
    {!!configurations.data?.length && <div><h3>Saved experiments</h3>
      <ul className="divide-y divide-border">{configurations.data.map(row => <li className="py-2" key={row.experimentId}>
        <Link className="strategy-link" to={href(experimentPatch(row))}>{short(row.experimentId)}</Link> · {row.status} · {row.assumptions.from} – {row.assumptions.to}
        {row.experimentId === experiment?.experimentId && " · Selected"} · {words(row.dataset.status)}
      </li>)}</ul></div>}
  </div>;
}

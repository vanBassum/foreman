import { useState } from "react"
import {
  AlertTriangle,
  ExternalLink,
  GitBranch,
  Pencil,
  Play,
  Plus,
  RefreshCw,
  RotateCw,
  Server,
  Square,
  Trash2,
} from "lucide-react"
import { useQueryClient } from "@tanstack/react-query"
import { useTranslation } from "react-i18next"
import { Navigate, useParams } from "react-router-dom"
import { toast } from "sonner"

import { ConfirmDialog } from "@/components/ConfirmDialog"
import { PageBody, PageHeader, Section } from "@/components/Page"
import { Alert, AlertDescription, AlertTitle } from "@/components/ui/alert"
import { Button } from "@/components/ui/button"
import {
  Dialog,
  DialogContent,
  DialogDescription,
  DialogFooter,
  DialogHeader,
  DialogTitle,
} from "@/components/ui/dialog"
import {
  Field,
  FieldDescription,
  FieldGroup,
  FieldLabel,
} from "@/components/ui/field"
import { Input } from "@/components/ui/input"
import {
  Select,
  SelectContent,
  SelectItem,
  SelectTrigger,
  SelectValue,
} from "@/components/ui/select"
import {
  Table,
  TableBody,
  TableCell,
  TableHead,
  TableHeader,
  TableRow,
} from "@/components/ui/table"
import type { TranslationKey } from "@/i18n"
import { ApiError } from "@/lib/api"

import {
  addEnvironmentProcess,
  environmentVsCode,
  refreshEnvironment,
  removeEnvironmentProcess,
  runInEnvironment,
  setEnvironmentWorker,
  updateEnvironmentProcess,
  WORKSPACE_KEY,
  type EnvironmentProcessInput,
} from "./api"
import { appUrl } from "./apps"
import type {
  Environment,
  EnvironmentProcess,
  EnvironmentRepository,
  Process,
  Project,
} from "./model"
import {
  EnvironmentDot,
  environmentHealth,
  environmentProcesses,
  ProcessDot,
} from "./ProcessBits"
import { Terminals } from "./ToolPanel"
import { VsCodeButton } from "./VsCodeButton"
import { useWorkspace } from "./WorkspaceProvider"

/* -------------------------------------------------------------------------- */
/*  A project's development environment: its own folder on one worker, each  */
/*  repository on a ref, and the project's apps running there. Sessions, an  */
/*  AI or the person here have it run another branch or commit; the worker   */
/*  switches without an agent, and goes back when the apps fail.             */
/* -------------------------------------------------------------------------- */

/** No worker in the select: the environment runs nowhere. */
const NOWHERE = "nowhere"

/** The API's refusals that say what to do, by their code. */
const ERROR_TEXT: Partial<Record<string, TranslationKey>> = {
  environment_has_no_worker: "environment.error.noWorker",
  session_has_no_branch: "environment.error.noBranch",
  ref_invalid: "environment.error.ref",
  name_in_use: "environment.error.nameInUse",
  directory_invalid: "environment.error.directory",
  too_many_processes: "environment.error.tooMany",
}

const shortCommit = (commit: string | null) => commit?.slice(0, 8) ?? "—"

function emptyEnvironment(project: Project): Environment {
  return {
    projectId: project.id,
    workerId: null,
    generation: 0,
    status: "none",
    error: null,
    repositories: project.repositories.map((r) => ({
      id: r.id,
      name: r.name,
      ref: null,
      commit: null,
    })),
    processes: [],
  }
}

export default function EnvironmentPage() {
  const { t } = useTranslation()
  const { projectId } = useParams()
  const queryClient = useQueryClient()
  const { loaded, projects, environments, processes, workers } = useWorkspace()
  const [running, setRunning] = useState<EnvironmentRepository | "all" | null>(
    null
  )
  const [editing, setEditing] = useState<EnvironmentProcess | "new" | null>(
    null
  )
  const [removing, setRemoving] = useState<EnvironmentProcess | null>(null)

  const project = projects.find((p) => p.id === projectId)
  if (!project) return loaded ? <Navigate to="/" replace /> : null

  const environment =
    environments.find((e) => e.projectId === project.id) ??
    emptyEnvironment(project)
  const live = environmentProcesses(environment, processes)
  const health = environmentHealth(environment, live)
  const worker = workers.find((w) => w.id === environment.workerId)
  const hosts = workers.filter(
    (w) => project.usableWorkers.includes(w.id) || w.id === environment.workerId
  )

  /** Runs a change; the API's refusal shows as a toast. Rejects, so a dialog stays open. */
  const act = async (change: Promise<unknown>) => {
    try {
      await change
    } catch (e) {
      const text = e instanceof ApiError ? ERROR_TEXT[e.code ?? ""] : undefined
      toast.error(t(text ?? "common.error"))
      throw e
    } finally {
      await queryClient.invalidateQueries({
        queryKey: WORKSPACE_KEY,
        exact: true,
      })
    }
  }
  const quietly = (change: Promise<unknown>) => act(change).catch(() => {})

  return (
    <>
      <PageHeader
        icon={<Server />}
        title={t("environment.title")}
        description={
          <span className="flex items-center gap-1.5">
            <EnvironmentDot health={health} />
            {t(`environment.status.${environment.status}`, {
              worker: worker?.name ?? "?",
            })}
          </span>
        }
      >
        <Select
          value={environment.workerId ?? NOWHERE}
          onValueChange={(value) =>
            quietly(
              setEnvironmentWorker(project.id, value === NOWHERE ? null : value)
            )
          }
        >
          <SelectTrigger
            size="sm"
            className="w-40"
            aria-label={t("environment.worker")}
          >
            <SelectValue />
          </SelectTrigger>
          <SelectContent>
            <SelectItem value={NOWHERE}>{t("environment.nowhere")}</SelectItem>
            {hosts.map((w) => (
              <SelectItem key={w.id} value={w.id}>
                {w.name}
                {!w.online && (
                  <span className="text-muted-foreground">
                    {" "}
                    ({t("environment.offline")})
                  </span>
                )}
              </SelectItem>
            ))}
          </SelectContent>
        </Select>
        <Button
          variant="outline"
          size="sm"
          disabled={!environment.workerId}
          title={t("environment.updateHint")}
          onClick={() => quietly(refreshEnvironment(project.id))}
        >
          <RefreshCw />
          {t("environment.update")}
        </Button>
        {worker?.mine && (
          <VsCodeButton
            queryKey={["environment", project.id]}
            load={() => environmentVsCode(project.id)}
          />
        )}
        <Button size="sm" onClick={() => setRunning("all")}>
          <GitBranch />
          {t("environment.run")}
        </Button>
      </PageHeader>

      <PageBody>
        {environment.error && (
          <Alert variant="destructive">
            <AlertTriangle />
            <AlertTitle>{t("environment.failed")}</AlertTitle>
            <AlertDescription>
              <pre className="font-mono text-xs whitespace-pre-wrap">
                {environment.error}
              </pre>
            </AlertDescription>
          </Alert>
        )}

        <Section
          title={t("environment.apps")}
          description={t("environment.appsDescription")}
        >
          <EnvironmentApps
            processes={live}
            empty={
              environment.workerId
                ? "environment.noApps"
                : "environment.noWorkerYet"
            }
          />
        </Section>

        <Section
          title={t("environment.version")}
          description={t("environment.versionDescription")}
        >
          {environment.repositories.length === 0 ? (
            <p className="text-xs text-muted-foreground">
              {t("details.noRepositories")}
            </p>
          ) : (
            <div className="rounded-lg border">
              <Table>
                <TableHeader>
                  <TableRow>
                    <TableHead>{t("environment.repository")}</TableHead>
                    <TableHead>{t("environment.ref")}</TableHead>
                    <TableHead>{t("environment.commit")}</TableHead>
                    <TableHead className="w-0" />
                  </TableRow>
                </TableHeader>
                <TableBody>
                  {environment.repositories.map((r) => (
                    <TableRow key={r.id}>
                      <TableCell className="font-medium">{r.name}</TableCell>
                      <TableCell className="font-mono text-xs">
                        {r.ref ?? (
                          <span className="font-sans text-muted-foreground">
                            {t("environment.defaultBranch")}
                          </span>
                        )}
                      </TableCell>
                      <TableCell
                        className="font-mono text-xs text-muted-foreground"
                        title={r.commit ?? undefined}
                      >
                        {shortCommit(r.commit)}
                      </TableCell>
                      <TableCell>
                        <Button
                          variant="ghost"
                          size="icon-sm"
                          title={t("environment.runIn", { name: r.name })}
                          aria-label={t("environment.runIn", { name: r.name })}
                          onClick={() => setRunning(r)}
                        >
                          <Pencil />
                        </Button>
                      </TableCell>
                    </TableRow>
                  ))}
                </TableBody>
              </Table>
            </div>
          )}
        </Section>

        <Section
          title={t("environment.processes")}
          description={t("environment.processesDescription")}
          actions={
            <Button
              variant="outline"
              size="sm"
              onClick={() => setEditing("new")}
            >
              <Plus />
              {t("environment.addProcess")}
            </Button>
          }
        >
          {environment.processes.length === 0 ? (
            <p className="text-xs text-muted-foreground">
              {t("environment.noProcesses")}
            </p>
          ) : (
            <ul className="flex flex-col divide-y rounded-lg border">
              {environment.processes.map((p) => (
                <ProcessRow
                  key={p.id}
                  process={p}
                  live={live.find(
                    (x) => x.name.toLowerCase() === p.name.toLowerCase()
                  )}
                  onEdit={() => setEditing(p)}
                  onRemove={() => setRemoving(p)}
                />
              ))}
            </ul>
          )}
        </Section>

        <Section title={t("environment.terminals")}>
          <div className="h-96 overflow-hidden rounded-lg border">
            <Terminals processes={live} empty="environment.noTerminals" />
          </div>
        </Section>
      </PageBody>

      {running && (
        <RunDialog
          project={project}
          environment={environment}
          repository={running === "all" ? null : running}
          onClose={() => setRunning(null)}
          onRun={async (target) => {
            await act(runInEnvironment(project.id, target))
            setRunning(null)
          }}
        />
      )}
      {editing && (
        <ProcessDialog
          project={project}
          process={editing === "new" ? null : editing}
          onClose={() => setEditing(null)}
          onSave={async (input) => {
            await act(
              editing === "new"
                ? addEnvironmentProcess(project.id, input)
                : updateEnvironmentProcess(project.id, editing.id, input)
            )
            setEditing(null)
          }}
        />
      )}
      {removing && (
        <ConfirmDialog
          open
          title={t("environment.removeProcess")}
          description={t("environment.removeConfirm", { name: removing.name })}
          confirmLabel={t("environment.removeProcess")}
          onCancel={() => setRemoving(null)}
          onConfirm={async () => {
            await quietly(removeEnvironmentProcess(project.id, removing.id))
            setRemoving(null)
          }}
        />
      )}
    </>
  )
}

/** The apps of the environment: one row per address a process listens on, to open in a new tab. */
function EnvironmentApps({
  processes,
  empty,
}: {
  processes: Process[]
  empty: TranslationKey
}) {
  const { t } = useTranslation()
  if (processes.length === 0)
    return <p className="text-xs text-muted-foreground">{t(empty)}</p>
  return (
    <ul className="grid grid-cols-[repeat(auto-fill,minmax(16rem,1fr))] gap-2">
      {processes.flatMap((p) =>
        p.status === "running" && p.ports.length > 0
          ? p.ports.map((port) => (
              <li key={`${p.id}-${port}`}>
                <a
                  href={appUrl(p.workerId, { port, path: "/" })}
                  target="_blank"
                  rel="noreferrer"
                  className="flex items-center gap-2 rounded-lg border px-3 py-2 text-sm hover:bg-muted"
                >
                  <ProcessDot status={p.status} />
                  <span className="font-medium">{p.name}</span>
                  <span className="font-mono text-xs text-muted-foreground">
                    :{port}
                  </span>
                  <span className="ml-auto flex items-center gap-1 text-xs text-primary">
                    {t("environment.open")}
                    <ExternalLink className="size-3.5" />
                  </span>
                </a>
              </li>
            ))
          : [
              <li
                key={p.id}
                className="flex items-center gap-2 rounded-lg border border-dashed px-3 py-2 text-sm text-muted-foreground"
              >
                <ProcessDot status={p.status} />
                <span className="font-medium text-foreground">{p.name}</span>
                <span className="truncate text-xs">
                  {p.status === "running"
                    ? t("details.processStarting")
                    : t(
                        p.status === "failed"
                          ? "details.processFailed"
                          : "details.processStopped"
                      )}
                </span>
              </li>,
            ]
      )}
    </ul>
  )
}

function ProcessRow({
  process,
  live,
  onEdit,
  onRemove,
}: {
  process: EnvironmentProcess
  /** As it runs now, if its worker reports it. */
  live: Process | undefined
  onEdit: () => void
  onRemove: () => void
}) {
  const { t } = useTranslation()
  const { actOnProcess } = useWorkspace()
  const running = live?.status === "running"
  return (
    <li className="flex flex-wrap items-center gap-3 p-3">
      <ProcessDot status={live?.status ?? "stopped"} />
      <div className="flex min-w-0 flex-1 flex-col">
        <span className="text-sm font-medium">{process.name}</span>
        <span className="truncate font-mono text-xs text-muted-foreground">
          {process.directory === "." ? "" : `${process.directory} `}&gt;{" "}
          {process.command}
        </span>
      </div>
      <div className="flex items-center">
        {live && (
          <Button
            variant="ghost"
            size="icon-sm"
            title={t(running ? "tools.restart" : "tools.start")}
            aria-label={t(running ? "tools.restart" : "tools.start")}
            onClick={() => void actOnProcess(live, "restart")}
          >
            {running ? <RotateCw /> : <Play />}
          </Button>
        )}
        {live && running && (
          <Button
            variant="ghost"
            size="icon-sm"
            title={t("tools.stop")}
            aria-label={t("tools.stop")}
            onClick={() => void actOnProcess(live, "stop")}
          >
            <Square />
          </Button>
        )}
        <Button
          variant="ghost"
          size="icon-sm"
          title={t("environment.editProcess")}
          aria-label={t("environment.editProcess")}
          onClick={onEdit}
        >
          <Pencil />
        </Button>
        <Button
          variant="ghost"
          size="icon-sm"
          title={t("environment.removeProcess")}
          aria-label={t("environment.removeProcess")}
          onClick={onRemove}
        >
          <Trash2 />
        </Button>
      </div>
    </li>
  )
}

/** What to run: the default branch, a session's branch, or a ref typed in. */
type Source = "default" | "ref" | `session:${string}`

const ALL_REPOSITORIES = "all"

function RunDialog({
  project,
  environment,
  repository,
  onClose,
  onRun,
}: {
  project: Project
  environment: Environment
  /** One repository to change; null for all. */
  repository: EnvironmentRepository | null
  onClose: () => void
  onRun: (target: {
    ref?: string | null
    sessionId?: string
    repositoryId?: string
  }) => Promise<void>
}) {
  const { t } = useTranslation()
  const { sessions, checkouts } = useWorkspace()
  const [repositoryId, setRepositoryId] = useState(
    repository?.id ?? ALL_REPOSITORIES
  )
  const [source, setSource] = useState<Source>(
    repository?.ref ? "ref" : "default"
  )
  const [ref, setRef] = useState(repository?.ref ?? "")
  const [busy, setBusy] = useState(false)
  // Sessions of the project with a branch: what they built, to try.
  const branches = sessions
    .filter((s) => s.projectId === project.id && s.checkoutId)
    .map((s) => ({
      session: s,
      branch: checkouts.find((c) => c.id === s.checkoutId)?.branch,
    }))
    .filter((x) => x.branch)
  const ready = !busy && (source !== "ref" || ref.trim().length > 0)

  return (
    <Dialog open onOpenChange={(next) => !next && onClose()}>
      <DialogContent>
        <form
          className="flex flex-col gap-4"
          onSubmit={async (e) => {
            e.preventDefault()
            if (!ready) return
            setBusy(true)
            try {
              await onRun({
                ...(repositoryId === ALL_REPOSITORIES ? {} : { repositoryId }),
                ...(source === "default"
                  ? { ref: null }
                  : source === "ref"
                    ? { ref: ref.trim() }
                    : { sessionId: source.slice("session:".length) }),
              })
            } catch {
              // Shown as a toast; the dialog stays open.
            } finally {
              setBusy(false)
            }
          }}
        >
          <DialogHeader>
            <DialogTitle>{t("environment.run")}</DialogTitle>
            <DialogDescription>
              {t("environment.runDescription")}
            </DialogDescription>
          </DialogHeader>

          <FieldGroup>
            <Field>
              <FieldLabel>{t("environment.repository")}</FieldLabel>
              <Select value={repositoryId} onValueChange={setRepositoryId}>
                <SelectTrigger className="w-full">
                  <SelectValue />
                </SelectTrigger>
                <SelectContent>
                  <SelectItem value={ALL_REPOSITORIES}>
                    {t("environment.allRepositories")}
                  </SelectItem>
                  {environment.repositories.map((r) => (
                    <SelectItem key={r.id} value={r.id}>
                      {r.name}
                    </SelectItem>
                  ))}
                </SelectContent>
              </Select>
            </Field>
            <Field>
              <FieldLabel>{t("environment.what")}</FieldLabel>
              <Select
                value={source}
                onValueChange={(v) => setSource(v as Source)}
              >
                <SelectTrigger className="w-full">
                  <SelectValue />
                </SelectTrigger>
                <SelectContent>
                  <SelectItem value="default">
                    {t("environment.defaultBranch")}
                  </SelectItem>
                  {branches.map(({ session, branch }) => (
                    <SelectItem
                      key={session.id}
                      value={`session:${session.id}`}
                    >
                      {session.title}
                      <span className="font-mono text-muted-foreground">
                        {" "}
                        {branch}
                      </span>
                    </SelectItem>
                  ))}
                  <SelectItem value="ref">
                    {t("environment.otherRef")}
                  </SelectItem>
                </SelectContent>
              </Select>
            </Field>
            {source === "ref" && (
              <Field>
                <FieldLabel htmlFor="environment-ref">
                  {t("environment.ref")}
                </FieldLabel>
                <Input
                  id="environment-ref"
                  value={ref}
                  maxLength={250}
                  autoFocus
                  placeholder="feature/login, v1.2, 3f2a9c1"
                  className="font-mono"
                  onChange={(e) => setRef(e.target.value)}
                />
                <FieldDescription>{t("environment.refHint")}</FieldDescription>
              </Field>
            )}
          </FieldGroup>

          <DialogFooter>
            <Button type="button" variant="outline" onClick={onClose}>
              {t("common.cancel")}
            </Button>
            <Button type="submit" disabled={!ready}>
              <Play />
              {t("environment.runIt")}
            </Button>
          </DialogFooter>
        </form>
      </DialogContent>
    </Dialog>
  )
}

function ProcessDialog({
  project,
  process,
  onClose,
  onSave,
}: {
  project: Project
  process: EnvironmentProcess | null
  onClose: () => void
  onSave: (input: EnvironmentProcessInput) => Promise<void>
}) {
  const { t } = useTranslation()
  const [name, setName] = useState(process?.name ?? "")
  const [command, setCommand] = useState(process?.command ?? "")
  const [directory, setDirectory] = useState(process?.directory ?? ".")
  const [busy, setBusy] = useState(false)
  const ready = !busy && name.trim().length > 0 && command.trim().length > 0

  return (
    <Dialog open onOpenChange={(next) => !next && onClose()}>
      <DialogContent>
        <form
          className="flex flex-col gap-4"
          onSubmit={async (e) => {
            e.preventDefault()
            if (!ready) return
            setBusy(true)
            try {
              await onSave({
                name: name.trim(),
                command: command.trim(),
                directory: directory.trim() || ".",
              })
            } catch {
              // Shown as a toast; the dialog stays open.
            } finally {
              setBusy(false)
            }
          }}
        >
          <DialogHeader>
            <DialogTitle>
              {process
                ? t("environment.editProcess")
                : t("environment.addProcess")}
            </DialogTitle>
            <DialogDescription>
              {t("environment.processFormDescription")}
            </DialogDescription>
          </DialogHeader>

          <FieldGroup>
            <Field>
              <FieldLabel htmlFor="process-name">
                {t("environment.processName")}
              </FieldLabel>
              <Input
                id="process-name"
                value={name}
                maxLength={60}
                placeholder="ui"
                autoFocus
                onChange={(e) => setName(e.target.value)}
              />
            </Field>
            <Field>
              <FieldLabel htmlFor="process-command">
                {t("environment.command")}
              </FieldLabel>
              <Input
                id="process-command"
                value={command}
                maxLength={2000}
                placeholder="npm install && npm run dev"
                className="font-mono"
                onChange={(e) => setCommand(e.target.value)}
              />
            </Field>
            <Field>
              <FieldLabel htmlFor="process-directory">
                {t("environment.directory")}
              </FieldLabel>
              <Input
                id="process-directory"
                value={directory}
                maxLength={300}
                list="process-directories"
                className="font-mono"
                onChange={(e) => setDirectory(e.target.value)}
              />
              <datalist id="process-directories">
                <option value="." />
                {project.repositories.map((r) => (
                  <option key={r.id} value={r.name} />
                ))}
              </datalist>
              <FieldDescription>
                {t("environment.directoryHint")}
              </FieldDescription>
            </Field>
          </FieldGroup>

          <DialogFooter>
            <Button type="button" variant="outline" onClick={onClose}>
              {t("common.cancel")}
            </Button>
            <Button type="submit" disabled={!ready}>
              {t("environment.saveProcess")}
            </Button>
          </DialogFooter>
        </form>
      </DialogContent>
    </Dialog>
  )
}

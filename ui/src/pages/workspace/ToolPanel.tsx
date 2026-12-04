import { useEffect, useRef, useState } from "react"
import {
  ChevronDown,
  ChevronUp,
  ExternalLink,
  FileText,
  Play,
  RotateCw,
  Square,
  X,
} from "lucide-react"
import { useTranslation } from "react-i18next"

import { Button } from "@/components/ui/button"
import {
  Select,
  SelectContent,
  SelectItem,
  SelectTrigger,
  SelectValue,
} from "@/components/ui/select"
import type { TranslationKey } from "@/i18n"
import { cn } from "@/lib/utils"

import { useMessages } from "./api"
import { appUrl } from "./apps"
import type { Process, Session } from "./model"
import { ProcessDot } from "./ProcessBits"
import { ALL_PROJECTS, ProjectApps, SessionInfo } from "./SessionDetails"
import { useWorkspace } from "./WorkspaceProvider"

/* -------------------------------------------------------------------------- */
/*  The panel below the sessions. Session follows the session in front (of   */
/*  the focused pane). Apps and terminals belong to a project: they follow    */
/*  the project of that session, unless another is picked. Files are of a     */
/*  worker, with their own choice of worker.                                  */
/* -------------------------------------------------------------------------- */

type Tool = "session" | "apps" | "terminals" | "files"
const TOOLS: { id: Tool; label: TranslationKey }[] = [
  { id: "session", label: "tools.session" },
  { id: "apps", label: "tools.apps" },
  { id: "terminals", label: "tools.terminals" },
  { id: "files", label: "tools.files" },
]
const PER_PROJECT: Tool[] = ["apps", "terminals"]
const PER_WORKER: Tool[] = ["files"]
export const ALL = "all"

function Terminal({ process: p }: { process: Process }) {
  const { t } = useTranslation()
  const { workers, projects, sessions, actOnProcess } = useWorkspace()
  const output = useRef<HTMLPreElement>(null)
  const project = projects.find((x) => x.id === p.projectId)
  const session = p.sessionId
    ? sessions.find((s) => s.id === p.sessionId)
    : undefined
  const running = p.status === "running"

  // Follow the output, unless the user scrolled up to read.
  const last = p.output.at(-1)
  useEffect(() => {
    const el = output.current
    if (el && el.scrollHeight - el.scrollTop - el.clientHeight < 48)
      el.scrollTop = el.scrollHeight
  }, [last, p.output.length])

  return (
    <div className="flex min-h-0 flex-col">
      <div className="flex shrink-0 items-center gap-1.5 px-3 py-1 text-xs">
        <ProcessDot status={p.status} />
        <span className="min-w-0 truncate text-muted-foreground">
          {workers.find((w) => w.id === p.workerId)?.name}
          {project && ` · ${project.name}`}
          {session && ` · ${session.title}`} /
        </span>
        <span className="shrink-0 font-medium">{p.name}</span>
        {running &&
          p.ports.map((port) => (
            <a
              key={port}
              href={appUrl(p.workerId, { port, path: "/" })}
              target="_blank"
              rel="noreferrer"
              className="inline-flex shrink-0 items-center gap-0.5 font-mono text-primary hover:underline"
            >
              :{port}
              <ExternalLink className="size-3" />
            </a>
          ))}
        {!running && p.exitCode !== null && (
          <span className="shrink-0 text-muted-foreground">
            {t("tools.exitCode", { code: p.exitCode })}
          </span>
        )}
        <span className="ml-auto flex shrink-0 items-center">
          <Button
            variant="ghost"
            size="icon-sm"
            title={t(running ? "tools.restart" : "tools.start")}
            aria-label={t(running ? "tools.restart" : "tools.start")}
            onClick={() => void actOnProcess(p, "restart")}
          >
            {running ? <RotateCw /> : <Play />}
          </Button>
          {running ? (
            <Button
              variant="ghost"
              size="icon-sm"
              title={t("tools.stop")}
              aria-label={t("tools.stop")}
              onClick={() => void actOnProcess(p, "stop")}
            >
              <Square />
            </Button>
          ) : (
            <Button
              variant="ghost"
              size="icon-sm"
              title={t("tools.remove")}
              aria-label={t("tools.remove")}
              onClick={() => void actOnProcess(p, "remove")}
            >
              <X />
            </Button>
          )}
        </span>
      </div>
      <pre
        ref={output}
        className="min-h-0 flex-1 overflow-auto px-3 pb-2 font-mono text-xs leading-relaxed"
      >
        <span className="text-muted-foreground">
          {p.directory === "." ? "" : `${p.directory} `}&gt; {p.command}
        </span>
        {"\n"}
        {p.output.join("\n")}
      </pre>
    </div>
  )
}

export function Terminals({ processes }: { processes: Process[] }) {
  const { t } = useTranslation()
  if (processes.length === 0)
    return (
      <p className="p-4 text-sm text-muted-foreground">
        {t("tools.noProjectProcesses")}
      </p>
    )

  return (
    // Side by side; on a phone below each other, each a screen's half at least.
    <div className="grid h-full auto-cols-[minmax(18rem,1fr)] grid-flow-col divide-x overflow-x-auto max-md:grid-flow-row max-md:auto-rows-[minmax(50%,1fr)] max-md:divide-x-0 max-md:divide-y max-md:overflow-x-hidden max-md:overflow-y-auto">
      {processes.map((p) => (
        <Terminal key={p.id} process={p} />
      ))}
    </div>
  )
}

export function Files({ workerId }: { workerId: string }) {
  const { t } = useTranslation()
  const { checkouts, projects, workers, files } = useWorkspace()
  const choices = checkouts.filter(
    (c) => workerId === ALL || c.workerId === workerId
  )
  const [checkoutId, setCheckoutId] = useState(choices[0]?.id ?? "")
  const [file, setFile] = useState<string | null>(null)
  const current = choices.find((c) => c.id === checkoutId) ?? choices[0]
  const list = current ? (files[current.id] ?? []) : []

  if (!current)
    return (
      <p className="p-4 text-sm text-muted-foreground">
        {t("tools.noCheckouts")}
      </p>
    )

  return (
    // The list beside the file; on a phone the file below the list.
    <div className="flex h-full min-h-0 max-md:flex-col">
      <div className="flex w-64 shrink-0 flex-col border-r max-md:min-h-0 max-md:w-full max-md:flex-1 max-md:border-r-0">
        <div className="p-2">
          <Select
            value={current.id}
            onValueChange={(id) => {
              setCheckoutId(id)
              setFile(null)
            }}
          >
            <SelectTrigger
              size="sm"
              className="w-full"
              aria-label={t("tools.checkout")}
            >
              <SelectValue />
            </SelectTrigger>
            <SelectContent>
              {choices.map((c) => (
                <SelectItem key={c.id} value={c.id}>
                  {projects.find((p) => p.id === c.projectId)?.name} ·{" "}
                  {c.branch} · {workers.find((w) => w.id === c.workerId)?.name}
                </SelectItem>
              ))}
            </SelectContent>
          </Select>
        </div>
        <ul className="min-h-0 flex-1 overflow-y-auto px-1 pb-2 font-mono text-xs">
          {list.map((path) => (
            <li key={path}>
              <button
                type="button"
                onClick={() => setFile(path)}
                className={cn(
                  "w-full truncate rounded-sm px-2 py-1 text-left hover:bg-muted",
                  file === path && "bg-muted font-medium"
                )}
              >
                {path}
              </button>
            </li>
          ))}
        </ul>
      </div>
      <div className="flex min-w-0 flex-1 flex-col items-center justify-center gap-2 p-4 text-sm text-muted-foreground max-md:flex-none max-md:border-t">
        {file ? (
          <>
            <FileText className="size-5" />
            <span className="font-mono text-xs text-foreground">
              {current.path}/{file}
            </span>
            {t("tools.fileContents")}
          </>
        ) : (
          t("tools.pickFile")
        )}
      </div>
    </div>
  )
}

/** The details of the session in front, with its conversation for the activity. */
export function OfSession({ session }: { session: Session }) {
  const messages = useMessages(session.id).data ?? []
  return <SessionInfo session={session} messages={messages} />
}

/** Following the session in front: its project, whichever that is. */
const FOLLOW = "follow"

/**
 * The project whose apps and terminals show: the one picked, or else the
 * project of the session in front (all projects without one).
 */
export function useProjectChoice(front: Session | undefined) {
  const [picked, setPicked] = useState<string | null>(null)
  const projectId = picked ?? front?.projectId ?? ALL_PROJECTS
  return {
    projectId,
    following: picked === null,
    pick: (value: string) => setPicked(value === FOLLOW ? null : value),
  }
}

/** Whose apps and terminals: the session's project, another, or all. */
export function ProjectSelect({
  choice,
  className,
}: {
  choice: ReturnType<typeof useProjectChoice>
  className?: string
}) {
  const { t } = useTranslation()
  const { projects } = useWorkspace()
  return (
    <Select
      value={choice.following ? FOLLOW : choice.projectId}
      onValueChange={choice.pick}
    >
      <SelectTrigger
        size="sm"
        className={cn("h-6 w-32 text-xs sm:w-44", className)}
        aria-label={t("tools.project")}
      >
        <SelectValue />
      </SelectTrigger>
      <SelectContent>
        <SelectItem value={FOLLOW}>
          {projects.find((p) => p.id === choice.projectId)?.name ??
            t("tools.allProjects")}{" "}
          <span className="text-muted-foreground">
            ({t("tools.followSession")})
          </span>
        </SelectItem>
        {projects.map((p) => (
          <SelectItem key={p.id} value={p.id}>
            {p.name}
          </SelectItem>
        ))}
        <SelectItem value={ALL_PROJECTS}>{t("tools.allProjects")}</SelectItem>
      </SelectContent>
    </Select>
  )
}

/** Processes of one project, or of all. */
export function useProjectProcesses(projectId: string) {
  const { processes } = useWorkspace()
  return processes.filter(
    (p) => projectId === ALL_PROJECTS || p.projectId === projectId
  )
}

/** Whose terminals and files: all workers, or one. */
export function WorkerSelect({
  value,
  onValueChange,
  className,
}: {
  value: string
  onValueChange: (workerId: string) => void
  className?: string
}) {
  const { t } = useTranslation()
  const { workers } = useWorkspace()
  return (
    <Select value={value} onValueChange={onValueChange}>
      <SelectTrigger
        size="sm"
        className={cn("h-6 w-28 text-xs sm:w-36", className)}
        aria-label={t("tools.worker")}
      >
        <SelectValue />
      </SelectTrigger>
      <SelectContent>
        <SelectItem value={ALL}>{t("tools.allWorkers")}</SelectItem>
        {workers.map((w) => (
          <SelectItem key={w.id} value={w.id} disabled={!w.online}>
            {w.name}
          </SelectItem>
        ))}
      </SelectContent>
    </Select>
  )
}

export function ToolPanel({
  collapsed,
  onCollapsedChange,
}: {
  collapsed: boolean
  onCollapsedChange: (collapsed: boolean) => void
}) {
  const { t } = useTranslation()
  const { sessions, panes, focusedPaneId } = useWorkspace()
  const [tool, setTool] = useState<Tool>("session")
  const pane = panes.find((p) => p.id === focusedPaneId)
  const front = sessions.find((s) => s.id === pane?.active)
  const [workerId, setWorkerId] = useState(ALL)
  const project = useProjectChoice(front)
  const shown = useProjectProcesses(project.projectId)

  return (
    <section
      aria-label={t("tools.title")}
      className="flex h-full min-h-0 flex-col bg-sidebar"
    >
      <div className="flex h-9 shrink-0 items-center gap-1 border-b px-2">
        <div
          role="tablist"
          className="flex min-w-0 items-center gap-0.5 overflow-x-auto"
        >
          {TOOLS.map(({ id, label }) => (
            <button
              key={id}
              type="button"
              role="tab"
              aria-selected={tool === id && !collapsed}
              onClick={() => {
                setTool(id)
                onCollapsedChange(false)
              }}
              className={cn(
                "shrink-0 rounded-md px-2 py-1 text-xs",
                tool === id && !collapsed
                  ? "bg-background font-medium text-foreground shadow-xs"
                  : "text-muted-foreground hover:text-foreground"
              )}
            >
              {t(label)}
            </button>
          ))}
        </div>
        <div className="ml-auto flex shrink-0 items-center gap-1">
          {!collapsed && PER_PROJECT.includes(tool) && (
            <ProjectSelect choice={project} />
          )}
          {!collapsed && PER_WORKER.includes(tool) && (
            <WorkerSelect value={workerId} onValueChange={setWorkerId} />
          )}
          <Button
            variant="ghost"
            size="icon-sm"
            aria-label={t(collapsed ? "tools.expand" : "tools.collapse")}
            title={t(collapsed ? "tools.expand" : "tools.collapse")}
            onClick={() => onCollapsedChange(!collapsed)}
          >
            {collapsed ? <ChevronUp /> : <ChevronDown />}
          </Button>
        </div>
      </div>
      {!collapsed && (
        <div className="min-h-0 flex-1 bg-background">
          {tool === "session" &&
            (front ? (
              <OfSession session={front} />
            ) : (
              <p className="p-4 text-sm text-muted-foreground">
                {t("tools.noSession")}
              </p>
            ))}
          {tool === "apps" && (
            <ProjectApps projectId={project.projectId} front={front} />
          )}
          {tool === "terminals" && <Terminals processes={shown} />}
          {tool === "files" && <Files key={workerId} workerId={workerId} />}
        </div>
      )}
    </section>
  )
}

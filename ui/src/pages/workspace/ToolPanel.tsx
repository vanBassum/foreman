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
import { environmentProcesses, ProcessDot } from "./ProcessBits"
import { SessionInfo } from "./SessionDetails"
import { useWorkspace } from "./WorkspaceProvider"

/* -------------------------------------------------------------------------- */
/*  The drawer below the sessions, folded by default: to watch what runs,     */
/*  not to type in. Terminals and processes follow the session in front (of   */
/*  the focused pane): its own, temporary processes, and those of its         */
/*  project's environment. Files are of a worker, with their own choice.      */
/* -------------------------------------------------------------------------- */

type Tool = "terminals" | "processes" | "files"
const TOOLS: { id: Tool; label: TranslationKey }[] = [
  { id: "terminals", label: "tools.terminals" },
  { id: "processes", label: "tools.processes" },
  { id: "files", label: "tools.files" },
]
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

export function Terminals({
  processes,
  empty = "tools.noSessionProcesses",
}: {
  processes: Process[]
  /** What to say when there are none. */
  empty?: TranslationKey
}) {
  const { t } = useTranslation()
  if (processes.length === 0)
    return <p className="p-4 text-sm text-muted-foreground">{t(empty)}</p>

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

/** The processes a session runs of its own, in its folder on its branch. */
export function useSessionProcesses(session: Session | undefined) {
  const { processes } = useWorkspace()
  return session ? processes.filter((p) => p.sessionId === session.id) : []
}

/** The processes of the environment of the session's project. */
function useEnvironmentProcesses(session: Session | undefined) {
  const { environments, processes } = useWorkspace()
  if (!session) return []
  const environment = environments.find(
    (e) => e.projectId === session.projectId
  )
  return environmentProcesses(environment, processes)
}

type Scope = "session" | "environment"

/**
 * The terminals of the session in front: its own processes, or those of its
 * project's environment. Its own come first when it has any.
 */
export function SessionTerminals({ session }: { session: Session }) {
  const { t } = useTranslation()
  const own = useSessionProcesses(session)
  const environment = useEnvironmentProcesses(session)
  const [picked, setPicked] = useState<Scope | null>(null)
  const scope = picked ?? (own.length > 0 ? "session" : "environment")
  const scopes: { id: Scope; label: TranslationKey; count: number }[] = [
    { id: "session", label: "tools.scopeSession", count: own.length },
    {
      id: "environment",
      label: "tools.scopeEnvironment",
      count: environment.length,
    },
  ]

  return (
    <div className="flex h-full min-h-0 flex-col">
      <div
        role="radiogroup"
        aria-label={t("tools.scope")}
        className="flex shrink-0 items-center gap-0.5 border-b px-2 py-1"
      >
        {scopes.map(({ id, label, count }) => (
          <button
            key={id}
            type="button"
            role="radio"
            aria-checked={scope === id}
            onClick={() => setPicked(id)}
            className={cn(
              "rounded px-2 py-0.5 text-xs",
              scope === id
                ? "bg-muted font-medium text-foreground"
                : "text-muted-foreground hover:text-foreground"
            )}
          >
            {t(label)}
            <span className="ml-1.5 text-muted-foreground tabular-nums">
              {count}
            </span>
          </button>
        ))}
      </div>
      <div className="min-h-0 flex-1">
        {scope === "session" ? (
          <Terminals processes={own} />
        ) : (
          <Terminals
            processes={environment}
            empty="tools.noEnvironmentProcesses"
          />
        )}
      </div>
    </div>
  )
}

/**
 * Every process of the session's project at a glance: the environment's and
 * those of its sessions, with where they listen. Stop, restart or remove
 * here; their output is under Terminals.
 */
function ProcessList({ session }: { session: Session }) {
  const { t } = useTranslation()
  const { processes, sessions, actOnProcess } = useWorkspace()
  const environment = useEnvironmentProcesses(session)
  const ofSessions = processes.filter(
    (p) => p.projectId === session.projectId && p.sessionId !== null
  )
  const all = [...environment, ...ofSessions]
  if (all.length === 0)
    return (
      <p className="p-4 text-sm text-muted-foreground">
        {t("tools.noProcesses")}
      </p>
    )

  const owner = (p: Process) =>
    p.sessionId === null
      ? t("environment.title")
      : (sessions.find((s) => s.id === p.sessionId)?.title ?? "")

  return (
    <div className="h-full overflow-auto">
      <table className="w-full text-xs">
        <thead className="sticky top-0 bg-background text-left text-muted-foreground">
          <tr className="[&>th]:px-3 [&>th]:py-1.5 [&>th]:font-normal">
            <th>{t("tools.process")}</th>
            <th className="max-sm:hidden">{t("tools.of")}</th>
            <th>{t("tools.status")}</th>
            <th>{t("tools.ports")}</th>
            <th>
              <span className="sr-only">{t("tools.actions")}</span>
            </th>
          </tr>
        </thead>
        <tbody className="divide-y">
          {all.map((p) => {
            const running = p.status === "running"
            return (
              <tr key={p.id} className="[&>td]:px-3 [&>td]:py-0.5">
                <td className="font-medium">{p.name}</td>
                <td className="max-w-48 truncate text-muted-foreground max-sm:hidden">
                  {owner(p)}
                </td>
                <td className="whitespace-nowrap">
                  <span className="inline-flex items-center gap-1.5">
                    <ProcessDot status={p.status} />
                    {t(
                      running
                        ? "tools.running"
                        : p.status === "failed"
                          ? "details.processFailed"
                          : "details.processStopped"
                    )}
                  </span>
                </td>
                <td className="font-mono">
                  {running &&
                    p.ports.map((port) => (
                      <a
                        key={port}
                        href={appUrl(p.workerId, { port, path: "/" })}
                        target="_blank"
                        rel="noreferrer"
                        className="mr-2 inline-flex items-center gap-0.5 text-primary hover:underline"
                      >
                        :{port}
                        <ExternalLink className="size-3" />
                      </a>
                    ))}
                </td>
                <td className="w-0 text-right whitespace-nowrap">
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
                </td>
              </tr>
            )
          })}
        </tbody>
      </table>
    </div>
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

/** In the folded bar: how many processes of the session in front run, and how many failed. */
function RunningSummary({ session }: { session: Session | undefined }) {
  const { t } = useTranslation()
  const all = [
    ...useSessionProcesses(session),
    ...useEnvironmentProcesses(session),
  ]
  const running = all.filter((p) => p.status === "running").length
  const failed = all.filter((p) => p.status === "failed").length
  return (
    <span className="flex shrink-0 items-center gap-3 text-xs text-muted-foreground max-sm:hidden">
      {running > 0 && (
        <span className="inline-flex items-center gap-1.5">
          <ProcessDot status="running" />
          {t("tools.runningCount", { count: running })}
        </span>
      )}
      {failed > 0 && (
        <span className="inline-flex items-center gap-1.5 text-destructive">
          <ProcessDot status="failed" />
          {t("tools.failedCount", { count: failed })}
        </span>
      )}
    </span>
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
  const [tool, setTool] = useState<Tool>("terminals")
  const pane = panes.find((p) => p.id === focusedPaneId)
  const front = sessions.find((s) => s.id === pane?.active)
  const [workerId, setWorkerId] = useState(ALL)
  const noSession = (
    <p className="p-4 text-sm text-muted-foreground">{t("tools.noSession")}</p>
  )

  return (
    <section
      aria-label={t("tools.title")}
      className="flex h-full min-h-0 flex-col"
    >
      <div className="flex h-8 shrink-0 items-center gap-1 border-b px-1.5">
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
                // The open tab once more folds the drawer away, as in an IDE.
                if (tool === id && !collapsed) return onCollapsedChange(true)
                setTool(id)
                onCollapsedChange(false)
              }}
              className={cn(
                "shrink-0 rounded px-2 py-0.5 text-xs",
                tool === id && !collapsed
                  ? "bg-muted font-medium text-foreground"
                  : "text-muted-foreground hover:text-foreground"
              )}
            >
              {t(label)}
            </button>
          ))}
        </div>
        <div className="ml-auto flex shrink-0 items-center gap-2">
          {collapsed && <RunningSummary session={front} />}
          {!collapsed && tool === "files" && (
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
        <div className="min-h-0 flex-1">
          {tool === "terminals" &&
            (front ? (
              <SessionTerminals key={front.id} session={front} />
            ) : (
              noSession
            ))}
          {tool === "processes" &&
            (front ? <ProcessList session={front} /> : noSession)}
          {tool === "files" && <Files key={workerId} workerId={workerId} />}
        </div>
      )}
    </section>
  )
}

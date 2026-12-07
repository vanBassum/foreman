import { useState, type ReactNode } from "react"
import {
  AppWindow,
  ChevronRight,
  Circle,
  CircleCheck,
  CircleDot,
  CircleSlash,
  ExternalLink,
  FolderGit2,
  Plus,
  Square,
  Trash2,
} from "lucide-react"
import { useTranslation } from "react-i18next"
import { Link } from "react-router-dom"

import { useQueryClient } from "@tanstack/react-query"
import { toast } from "sonner"

import { ConfirmDialog } from "@/components/ConfirmDialog"
import { Button } from "@/components/ui/button"
import { Input } from "@/components/ui/input"
import {
  Select,
  SelectContent,
  SelectItem,
  SelectTrigger,
  SelectValue,
} from "@/components/ui/select"

import { ApiError } from "@/lib/api"
import { cn } from "@/lib/utils"

import {
  deleteSession,
  setSessionGoal,
  stopSession,
  WORKSPACE_KEY,
} from "./api"
import { appUrl, mentionedPorts } from "./apps"
import {
  EnvironmentDot,
  environmentHealth,
  environmentProcesses,
  ProcessDot,
} from "./ProcessBits"

import type { Goal, GoalStatus, Message, Process, Session } from "./model"
import {
  ContextMeter,
  modelName,
  StartedBy,
  StatusDot,
  tokens,
  useClockTime,
  useTimeAgo,
} from "./SessionBits"
import { useWorkspace } from "./WorkspaceProvider"

/** How many of the agent's last steps the activity list shows. */
const ACTIVITY = 5

/** How many of the project's goals show before "All goals". */
const GOALS = 5

/* -------------------------------------------------------------------------- */
/*  The session in front, as one quiet column: the inspector beside the       */
/*  sessions, and the Info tab on a phone. The session itself first, then    */
/*  its project's goals, the apps (the session's own, temporary ones, and     */
/*  the project's environment), and what the agent did last. Usage and the   */
/*  repositories are folded away: rarely needed, always there.               */
/* -------------------------------------------------------------------------- */

/** A section: a small heading, no box around it; sections are divided by a rule. */
function Block({
  title,
  action,
  children,
}: {
  title: string
  /** A small link or button at the heading's right. */
  action?: ReactNode
  children: ReactNode
}) {
  return (
    <section className="flex flex-col gap-2 px-3 py-3">
      <div className="flex items-center justify-between gap-2">
        <h3 className="text-[11px] font-medium tracking-wide text-muted-foreground uppercase">
          {title}
        </h3>
        {action}
      </div>
      {children}
    </section>
  )
}

function Row({ label, children }: { label: string; children: ReactNode }) {
  return (
    <div className="flex min-h-6 items-center justify-between gap-3 text-xs">
      <span className="shrink-0 text-muted-foreground">{label}</span>
      <span className="flex min-w-0 items-center justify-end truncate text-right">
        {children}
      </span>
    </div>
  )
}

/** The worker a session runs on, or is bound to. */
function useSessionWorker(session: Session) {
  const { checkouts, workers } = useWorkspace()
  const checkout = checkouts.find((c) => c.id === session.checkoutId)
  const worker = workers.find(
    (w) => w.id === (checkout?.workerId ?? session.workerId)
  )
  return { checkout, worker }
}

/** No goal: the session works on its own. */
const NO_GOAL = "none"

/** Which goal of its project the session works towards; changed in place. */
function SessionGoal({ session }: { session: Session }) {
  const { t } = useTranslation()
  const { goals } = useWorkspace()
  const queryClient = useQueryClient()
  const own = goals.filter((g) => g.projectId === session.projectId)
  if (own.length === 0)
    return <span className="text-muted-foreground">{t("details.noGoals")}</span>
  return (
    <Select
      value={session.goalId ?? NO_GOAL}
      onValueChange={(v) =>
        setSessionGoal(session.id, v === NO_GOAL ? null : v).then(
          () =>
            queryClient.invalidateQueries({
              queryKey: WORKSPACE_KEY,
              exact: true,
            }),
          () => toast.error(t("common.error"))
        )
      }
    >
      <SelectTrigger
        size="sm"
        className="h-6 max-w-44 border-transparent px-1.5 text-xs shadow-none hover:border-input dark:bg-transparent"
        aria-label={t("details.goal")}
      >
        <SelectValue />
      </SelectTrigger>
      <SelectContent>
        <SelectItem value={NO_GOAL}>{t("newSession.noGoal")}</SelectItem>
        {own.map((g) => (
          <SelectItem key={g.id} value={g.id}>
            {g.title}
          </SelectItem>
        ))}
      </SelectContent>
    </Select>
  )
}

/** A quiet button among the session's actions. */
function Action({
  icon,
  label,
  title,
  disabled,
  danger,
  onClick,
}: {
  icon: ReactNode
  label: string
  title?: string
  disabled?: boolean
  danger?: boolean
  onClick: () => void
}) {
  return (
    <button
      type="button"
      onClick={onClick}
      disabled={disabled}
      title={title}
      className={`flex items-center gap-1.5 rounded-md px-1 py-0.5 text-xs text-muted-foreground disabled:pointer-events-none disabled:opacity-50 [&_svg]:size-3.5 ${danger ? "hover:text-destructive" : "hover:text-foreground"}`}
    >
      {icon}
      {label}
    </button>
  )
}

/**
 * What can be done with the session as a whole: stop its agent, delete it (after asking; its tabs close once the list no longer has it).
 */
function SessionActions({ session }: { session: Session }) {
  const { t } = useTranslation()
  const queryClient = useQueryClient()
  const [asking, setAsking] = useState(false)
  const refresh = () =>
    queryClient.invalidateQueries({ queryKey: WORKSPACE_KEY, exact: true })
  const busy =
    session.status === "running" ||
    session.status === "queued" ||
    session.status === "waiting"
  const act = (call: (id: string) => Promise<unknown>) => () =>
    call(session.id).then(refresh, () => toast.error(t("common.error")))
  const fail = (e: unknown) => {
    const code = e instanceof ApiError ? e.code : null
    toast.error(
      code === "session_running"
        ? t("details.deleteRunning")
        : code === "owner_only"
          ? t("details.deleteOwnerOnly")
          : t("common.error")
    )
  }
  return (
    <div className="-mx-1 flex flex-wrap items-center gap-x-3 gap-y-1 pt-1">
      {busy && (
        <Action
          icon={<Square />}
          label={t(session.stopping ? "details.stopping" : "details.stop")}
          title={t("details.stopHint")}
          disabled={session.stopping}
          onClick={act(stopSession)}
        />
      )}
      <Action
        icon={<Trash2 />}
        label={t("details.delete")}
        title={
          session.status === "running" ? t("details.deleteRunning") : undefined
        }
        disabled={session.status === "running"}
        danger
        onClick={() => setAsking(true)}
      />
      {asking && (
        <ConfirmDialog
          open
          title={t("details.delete")}
          description={t("details.deleteConfirm", { title: session.title })}
          confirmLabel={t("details.delete")}
          onCancel={() => setAsking(false)}
          onConfirm={async () => {
            await deleteSession(session.id).then(
              () =>
                queryClient.invalidateQueries({
                  queryKey: WORKSPACE_KEY,
                  exact: true,
                }),
              fail
            )
            setAsking(false)
          }}
        />
      )}
    </div>
  )
}

function SessionBlock({ session }: { session: Session }) {
  const { t } = useTranslation()
  const clock = useClockTime()
  const { checkout, worker } = useSessionWorker(session)
  return (
    <Block title={t("details.session")}>
      <Row label={t("details.status")}>
        <span className="inline-flex items-center gap-1.5">
          <StatusDot status={session.status} />
          {t(`workspace.status.${session.status}`)}
        </span>
      </Row>
      <Row label={t("details.worker")}>
        {worker ? (
          <span
            className="inline-flex min-w-0 items-center gap-1.5"
            title={worker.online ? undefined : t("workspace.workerOffline")}
          >
            <span
              className={cn(
                "size-1.5 shrink-0 rounded-full",
                worker.online ? "bg-primary" : "bg-muted-foreground/40"
              )}
            />
            <span className="truncate">{worker.name}</span>
          </span>
        ) : (
          <span className="text-muted-foreground">{t("details.noWorker")}</span>
        )}
      </Row>
      <Row label={t("details.branch")}>
        {checkout ? (
          <span className="truncate font-mono" title={checkout.branch}>
            {checkout.branch}
          </span>
        ) : (
          <span className="text-muted-foreground">—</span>
        )}
      </Row>
      {session.model ? (
        <Row label={t("details.model")}>
          <span
            className="truncate"
            title={t("details.modelValue", {
              model: modelName(session.model),
              effort: session.effort,
              limit: tokens(session.contextLimit),
            })}
          >
            {modelName(session.model)}
            <span className="text-muted-foreground"> · {session.effort}</span>
          </span>
        </Row>
      ) : null}
      {session.contextTokens ? (
        <Row label={t("details.context")}>
          <ContextMeter session={session} className="h-auto px-0" />
        </Row>
      ) : null}
      <Row label={t("details.started")}>
        <span className="inline-flex min-w-0 items-center gap-1.5">
          {clock(session.createdAt)}
          <StartedBy actor={session.startedBy} />
        </span>
      </Row>
      <Row label={t("details.goal")}>
        <SessionGoal session={session} />
      </Row>
      <SessionActions session={session} />
    </Block>
  )
}

const GOAL_ICON: Record<GoalStatus, ReactNode> = {
  open: <Circle className="text-muted-foreground" />,
  inProgress: <CircleDot className="text-primary" />,
  done: <CircleCheck className="text-primary" />,
  cancelled: <CircleSlash className="text-muted-foreground" />,
}

/** The project's goals still to reach, the session's own on top. */
function GoalsBlock({ session }: { session: Session }) {
  const { t } = useTranslation()
  const { goals } = useWorkspace()
  const own = goals.filter(
    (g) =>
      g.projectId === session.projectId &&
      (g.id === session.goalId ||
        g.status === "open" ||
        g.status === "inProgress")
  )
  if (own.length === 0) return null
  const linkedFirst = [
    ...own.filter((g) => g.id === session.goalId),
    ...own.filter((g) => g.id !== session.goalId),
  ]
  return (
    <Block
      title={t("goals.title")}
      action={
        <Link
          to={`/projects/${encodeURIComponent(session.projectId)}`}
          className="text-xs text-muted-foreground hover:text-foreground"
        >
          {t("details.allGoals")}
        </Link>
      }
    >
      <ul className="flex flex-col gap-1">
        {linkedFirst.slice(0, GOALS).map((g) => (
          <GoalRow key={g.id} goal={g} linked={g.id === session.goalId} />
        ))}
      </ul>
    </Block>
  )
}

function GoalRow({ goal, linked }: { goal: Goal; linked: boolean }) {
  const { t } = useTranslation()
  return (
    <li
      className="flex items-center gap-2 text-xs [&_svg]:size-3.5 [&_svg]:shrink-0"
      title={t(`goals.statuses.${goal.status}`)}
    >
      {GOAL_ICON[goal.status]}
      <span className={cn("min-w-0 flex-1 truncate", linked && "font-medium")}>
        {goal.title}
      </span>
      {linked && (
        <span className="shrink-0 text-muted-foreground">
          {t("details.thisSession")}
        </span>
      )}
    </li>
  )
}

function ActivityBlock({ messages }: { messages: Message[] }) {
  const { t } = useTranslation()
  const ago = useTimeAgo()
  const activity = messages
    .filter((m) => m.author.kind === "agent")
    .flatMap((m) => m.steps.map((step) => ({ step, at: m.createdAt })))
    .slice(-ACTIVITY)
    .reverse()
  return (
    <Block title={t("details.activity")}>
      {activity.length ? (
        <ul className="flex flex-col gap-1.5">
          {activity.map((a, i) => (
            <li key={i} className="flex items-center gap-2 text-xs">
              <CircleCheck className="size-3.5 shrink-0 text-muted-foreground" />
              <span className="min-w-0 flex-1 truncate" title={a.step}>
                {a.step}
              </span>
              <span className="shrink-0 text-muted-foreground">
                {ago(a.at)}
              </span>
            </li>
          ))}
        </ul>
      ) : (
        <p className="text-xs text-muted-foreground">
          {t("details.noActivity")}
        </p>
      )}
    </Block>
  )
}

/** What is seldom needed: the agent's usage and the project's repositories, folded. */
function MoreBlock({ session }: { session: Session }) {
  const { t } = useTranslation()
  const { projects } = useWorkspace()
  const project = projects.find((p) => p.id === session.projectId)
  const usage = session.usage
  return (
    <details className="group/more px-3 py-2">
      <summary className="flex cursor-pointer list-none items-center gap-1 py-1 text-[11px] font-medium tracking-wide text-muted-foreground uppercase hover:text-foreground [&::-webkit-details-marker]:hidden">
        <ChevronRight className="size-3.5 transition-transform group-open/more:rotate-90" />
        {t("details.more")}
      </summary>
      <div className="flex flex-col gap-3 pt-2">
        {usage?.calls ? (
          <div title={t("details.usageHint")} className="flex flex-col gap-1">
            <p className="text-xs font-medium">{t("details.usage")}</p>
            <Row label={t("details.usageCalls")}>
              {usage.calls.toLocaleString()}
            </Row>
            <Row label={t("details.usageInOut")}>
              {tokens(usage.inputTokens)} / {tokens(usage.outputTokens)}
            </Row>
            <Row label={t("details.usageCache")}>
              {tokens(usage.cacheReadTokens)} / {tokens(usage.cacheWriteTokens)}
            </Row>
            {usage.peakContextTokens ? (
              <Row label={t("details.usagePeak")}>
                {tokens(usage.peakContextTokens)}
              </Row>
            ) : null}
          </div>
        ) : null}
        <div className="flex flex-col gap-1">
          <p className="text-xs font-medium">{t("details.repositories")}</p>
          {project?.repositories.length ? (
            <ul className="flex flex-col gap-1">
              {project.repositories.map((r) => (
                <li
                  key={r.id}
                  className="flex items-center gap-2 text-xs"
                  title={r.url}
                >
                  <FolderGit2 className="size-3.5 shrink-0 text-muted-foreground" />
                  <span className="truncate">{r.name}</span>
                </li>
              ))}
            </ul>
          ) : (
            <p className="text-xs text-muted-foreground">
              {t("details.noRepositories")}
            </p>
          )}
        </div>
      </div>
    </details>
  )
}

export function SessionInfo({
  session,
  messages,
}: {
  session: Session
  messages: Message[]
}) {
  return (
    <div className="flex h-full flex-col divide-y overflow-y-auto">
      <SessionBlock session={session} />
      <GoalsBlock session={session} />
      <SessionApps session={session} messages={messages} />
      <ProjectApps projectId={session.projectId} />
      <ActivityBlock messages={messages} />
      <MoreBlock session={session} />
    </div>
  )
}

/**
 * The project's apps: what its development environment runs, for everyone
 * in the project and every session. A session's own apps are temporary and
 * listed apart, above.
 */
function ProjectApps({ projectId }: { projectId: string }) {
  const { t } = useTranslation()
  const { environments, processes } = useWorkspace()
  const environment = environments.find((e) => e.projectId === projectId)
  const running = environmentProcesses(environment, processes)
  const health = environmentHealth(environment, running)
  const listening = running.filter(
    (p) => p.status === "running" && p.ports.length > 0
  )
  return (
    <Block
      title={t("details.projectApps")}
      action={
        <Link
          to={`/projects/${encodeURIComponent(projectId)}/environment`}
          className="flex items-center gap-1.5 text-xs text-muted-foreground hover:text-foreground"
        >
          <EnvironmentDot health={health} />
          {t("environment.title")}
        </Link>
      }
    >
      {listening.length > 0 ? (
        <ul className="flex flex-col gap-0.5">
          {listening.flatMap((p) =>
            p.ports.map((port) => (
              <li key={`${p.id}-${port}`}>
                <AppLink workerId={p.workerId} port={port} label={p.name} />
              </li>
            ))
          )}
        </ul>
      ) : (
        <p className="text-xs text-muted-foreground">
          {t(`environment.health.${health}`)}
        </p>
      )}
    </Block>
  )
}

/**
 * The session's apps: what it runs of its own (in its folder, on its branch),
 * the localhost addresses its agent mentioned, and any other port of its
 * worker. Temporary: they go with the session.
 */
function SessionApps({
  session,
  messages,
}: {
  session: Session
  messages: Message[]
}) {
  const { processes } = useWorkspace()
  const { worker } = useSessionWorker(session)
  const own = processes.filter((p) => p.sessionId === session.id)
  // What the environment serves is not mentioned again.
  const served = processes.filter(
    (p) =>
      p.projectId === session.projectId &&
      (p.sessionId === null || p.sessionId === session.id)
  )
  return (
    <Apps
      own={own}
      served={served}
      worker={worker ? { id: worker.id, mine: worker.mine } : null}
      messages={messages}
    />
  )
}

export function AppLink({
  workerId,
  port,
  label,
}: {
  workerId: string
  port: number
  label?: string
}) {
  return (
    <a
      href={appUrl(workerId, { port, path: "/" })}
      target="_blank"
      rel="noreferrer"
      className="group/app -mx-1 flex items-center gap-2 rounded-md px-1 py-1 text-xs hover:bg-muted"
    >
      <AppWindow className="size-3.5 shrink-0 text-muted-foreground" />
      <span className="min-w-0 flex-1 truncate">
        {label && <span className="font-medium">{label} </span>}
        <span className="font-mono text-muted-foreground">:{port}</span>
      </span>
      <ExternalLink className="size-3.5 shrink-0 text-muted-foreground opacity-0 group-hover/app:opacity-100" />
    </a>
  )
}

/**
 * Apps opened through Foreman in a new tab: what the processes listen on
 * (the daemon reads their addresses from their output), the localhost
 * addresses the agent mentioned, and any other port.
 */
function Apps({
  own,
  served,
  worker,
  messages,
}: {
  own: Process[]
  /** Processes whose ports are not offered again as mentioned. */
  served: Process[]
  /** The worker of the session, for the ports it mentioned and any other port; on someone else's only the project's processes open. */
  worker: { id: string; mine: boolean } | null
  messages: Message[]
}) {
  const { t } = useTranslation()
  const [port, setPort] = useState("")
  const [asking, setAsking] = useState(false)
  const mine = worker?.mine ?? false
  const workerId = worker?.id ?? ""
  const listening = new Set(
    served.filter((p) => p.status === "running").flatMap((p) => p.ports)
  )
  const mentioned = mine
    ? mentionedPorts(messages).filter((p) => !listening.has(p))
    : []
  const valid =
    /^\d{1,5}$/.test(port) && Number(port) > 0 && Number(port) <= 65535

  return (
    <Block
      title={t("details.sessionApps")}
      action={
        mine && !asking ? (
          <button
            type="button"
            onClick={() => setAsking(true)}
            className="flex items-center gap-1 text-xs text-muted-foreground hover:text-foreground"
          >
            <Plus className="size-3.5" />
            {t("details.otherPort")}
          </button>
        ) : undefined
      }
    >
      {own.length > 0 && (
        <ul className="flex flex-col gap-0.5">
          {own.map((p) =>
            p.status === "running" && p.ports.length > 0 ? (
              p.ports.map((listening) => (
                <li key={`${p.id}-${listening}`}>
                  <AppLink
                    workerId={p.workerId}
                    port={listening}
                    label={p.name}
                  />
                </li>
              ))
            ) : (
              <li
                key={p.id}
                className="flex items-center gap-2 py-1 text-xs text-muted-foreground"
              >
                <ProcessDot status={p.status} />
                <span className="font-medium text-foreground">{p.name}</span>
                <span className="truncate">
                  {p.status === "running"
                    ? t("details.processStarting")
                    : t(
                        p.status === "failed"
                          ? "details.processFailed"
                          : "details.processStopped"
                      )}
                </span>
              </li>
            )
          )}
        </ul>
      )}
      {mentioned.length > 0 && (
        <ul className="flex flex-col gap-0.5">
          {mentioned.map((p) => (
            <li key={p}>
              <AppLink workerId={workerId} port={p} />
            </li>
          ))}
        </ul>
      )}
      {own.length === 0 && mentioned.length === 0 && !asking && (
        <p className="text-xs text-muted-foreground">{t("details.appsHint")}</p>
      )}
      {mine && asking && (
        <form
          className="flex gap-1.5"
          onSubmit={(e) => {
            e.preventDefault()
            if (!valid) return
            window.open(
              appUrl(workerId, { port: Number(port), path: "/" }),
              "_blank",
              "noopener"
            )
          }}
        >
          <Input
            autoFocus
            value={port}
            onChange={(e) => setPort(e.target.value.trim())}
            onKeyDown={(e) => e.key === "Escape" && setAsking(false)}
            inputMode="numeric"
            placeholder={t("details.port")}
            aria-label={t("details.port")}
            className="h-7 font-mono text-xs"
          />
          <Button type="submit" size="sm" variant="outline" disabled={!valid}>
            {t("details.open")}
          </Button>
        </form>
      )}
    </Block>
  )
}

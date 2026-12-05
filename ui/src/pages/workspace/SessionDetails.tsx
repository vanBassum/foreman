import { useState, type ReactNode } from "react"
import {
  AppWindow,
  Archive,
  ArchiveRestore,
  CircleCheck,
  ExternalLink,
  FolderGit2,
  GitBranch,
  Plus,
  Square,
  Trash2,
} from "lucide-react"
import { useTranslation } from "react-i18next"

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

import {
  archiveSession,
  deleteSession,
  useMessages,
  restoreSession,
  setSessionGoal,
  stopSession,
  WORKSPACE_KEY,
} from "./api"
import { appUrl, mentionedPorts } from "./apps"
import { ProcessDot } from "./ProcessBits"

import type { Message, Process, Session } from "./model"
import {
  ContextMeter,
  modelName,
  StartedBy,
  tokens,
  useClockTime,
  useTimeAgo,
} from "./SessionBits"
import { useWorkspace } from "./WorkspaceProvider"

/** How many of the agent's last steps the activity list shows. */
const ACTIVITY = 5

/* -------------------------------------------------------------------------- */
/*  The session in front, as tabs of the panel below: its project and         */
/*  repositories, where and since when it runs, what the agent did last, and  */
/*  its apps. Below rather than beside, so it fits a phone as well.           */
/* -------------------------------------------------------------------------- */

/** A quiet section: a small muted heading, no rules between them. */
function Block({ title, children }: { title: string; children: ReactNode }) {
  return (
    <section className="flex flex-col gap-2 px-4 py-3">
      <h3 className="text-xs font-medium text-muted-foreground">{title}</h3>
      {children}
    </section>
  )
}

function Row({ label, children }: { label: string; children: ReactNode }) {
  return (
    <div className="flex items-center justify-between gap-3 text-xs">
      <span className="text-muted-foreground">{label}</span>
      <span className="min-w-0 truncate text-right">{children}</span>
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
        className="max-w-48"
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
 * What can be done with the session as a whole: stop its agent, archive or
 * restore it, delete it (after asking; its tabs close once the list no longer has it).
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
    <div className="flex flex-wrap items-center gap-x-3 gap-y-1">
      {busy && (
        <Action
          icon={<Square />}
          label={t(session.stopping ? "details.stopping" : "details.stop")}
          title={t("details.stopHint")}
          disabled={session.stopping}
          onClick={act(stopSession)}
        />
      )}
      {session.archivedAt ? (
        <Action
          icon={<ArchiveRestore />}
          label={t("details.restore")}
          onClick={act(restoreSession)}
        />
      ) : (
        !busy && (
          <Action
            icon={<Archive />}
            label={t("details.archive")}
            title={t("details.archiveHint")}
            onClick={act(archiveSession)}
          />
        )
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

export function SessionInfo({
  session,
  messages,
}: {
  session: Session
  messages: Message[]
}) {
  const { t } = useTranslation()
  const { projects } = useWorkspace()
  const clock = useClockTime()
  const ago = useTimeAgo()
  const project = projects.find((p) => p.id === session.projectId)
  const { checkout, worker } = useSessionWorker(session)
  const activity = messages
    .filter((m) => m.author.kind === "agent")
    .flatMap((m) => m.steps.map((step) => ({ step, at: m.createdAt })))
    .slice(-ACTIVITY)
    .reverse()

  return (
    <div className="grid h-full grid-cols-[repeat(auto-fill,minmax(16rem,1fr))] content-start overflow-y-auto">
      <Block title={t("details.project")}>
        <p className="truncate text-sm font-medium">{project?.name}</p>
        {project?.repositories.length ? (
          <ul className="flex flex-col gap-1.5">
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
      </Block>

      <Block title={t("details.session")}>
        <Row label={t("details.started")}>{clock(session.createdAt)}</Row>
        <Row label={t("details.startedBy")}>
          <StartedBy actor={session.startedBy} />
        </Row>
        <Row label={t("details.worker")}>
          {worker?.name ?? (
            <span className="text-muted-foreground">
              {t("details.noWorker")}
            </span>
          )}
        </Row>
        {session.model ? (
          <Row label={t("details.model")}>
            {t("details.modelValue", {
              model: modelName(session.model),
              effort: session.effort,
              limit: tokens(session.contextLimit),
            })}
          </Row>
        ) : null}
        {session.contextTokens ? (
          <Row label={t("details.context")}>
            <ContextMeter session={session} className="px-0" />
          </Row>
        ) : null}
        <Row label={t("details.branch")}>
          {checkout ? (
            <span className="inline-flex items-center gap-1 font-mono">
              <GitBranch className="size-3 shrink-0" />
              {checkout.branch}
            </span>
          ) : (
            <span className="text-muted-foreground">—</span>
          )}
        </Row>
        <Row label={t("details.goal")}>
          <SessionGoal session={session} />
        </Row>
        {session.archivedAt && (
          <Row label={t("details.archived")}>{clock(session.archivedAt)}</Row>
        )}
        <SessionActions session={session} />
      </Block>

      {session.usage?.calls ? (
        <Block title={t("details.usage")}>
          <div title={t("details.usageHint")} className="flex flex-col gap-2">
            <Row label={t("details.usageCalls")}>
              {session.usage.calls.toLocaleString()}
            </Row>
            <Row label={t("details.usageInOut")}>
              {tokens(session.usage.inputTokens)} /{" "}
              {tokens(session.usage.outputTokens)}
            </Row>
            <Row label={t("details.usageCache")}>
              {tokens(session.usage.cacheReadTokens)} /{" "}
              {tokens(session.usage.cacheWriteTokens)}
            </Row>
            {session.usage.peakContextTokens ? (
              <Row label={t("details.usagePeak")}>
                {tokens(session.usage.peakContextTokens)}
              </Row>
            ) : null}
          </div>
        </Block>
      ) : null}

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
    </div>
  )
}

/** Every project, in the apps' and terminals' choice of project. */
export const ALL_PROJECTS = "all"

/**
 * The apps of a project (or of all), on whichever worker they run. With the
 * session in front of that project, also the ports its agent mentioned and
 * a box for any other port of its worker.
 */
export function ProjectApps({
  projectId,
  front,
}: {
  projectId: string
  front?: Session
}) {
  const ofFront =
    front && (projectId === ALL_PROJECTS || front.projectId === projectId)
      ? front
      : undefined
  return (
    <div className="h-full overflow-y-auto">
      {ofFront ? (
        <AppsWithSession projectId={projectId} session={ofFront} />
      ) : (
        <Apps projectId={projectId} worker={null} messages={[]} />
      )}
    </div>
  )
}

function AppsWithSession({
  projectId,
  session,
}: {
  projectId: string
  session: Session
}) {
  const messages = useMessages(session.id).data ?? []
  const { worker } = useSessionWorker(session)
  return (
    <Apps
      projectId={projectId}
      worker={worker ? { id: worker.id, mine: worker.mine } : null}
      messages={messages}
    />
  )
}

function AppLink({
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
      className="flex items-center gap-2 rounded-md px-1 py-1 text-xs hover:bg-muted"
    >
      <AppWindow className="size-4 shrink-0 text-muted-foreground" />
      <span className="min-w-0 flex-1 truncate">
        {label && <span className="font-medium">{label} </span>}
        <span className="font-mono text-muted-foreground">
          localhost:{port}
        </span>
      </span>
      <ExternalLink className="size-3.5 shrink-0 text-muted-foreground" />
    </a>
  )
}

/**
 * The apps of the session's project, opened through Foreman in a new tab:
 * what its processes listen on (the daemon reads their addresses from their
 * output), the localhost addresses the agent mentioned, and any other port.
 */
function Apps({
  projectId,
  worker,
  messages,
}: {
  projectId: string
  /** The worker of the session in front, for the ports it mentioned and any other port; on someone else's only the project's processes open. */
  worker: { id: string; mine: boolean } | null
  messages: Message[]
}) {
  const { t } = useTranslation()
  const { processes, sessions, projects } = useWorkspace()
  const [port, setPort] = useState("")
  const [asking, setAsking] = useState(false)
  const all = projectId === ALL_PROJECTS
  const own = all
    ? processes
    : processes.filter((p) => p.projectId === projectId)
  const mine = worker?.mine ?? false
  const workerId = worker?.id ?? ""
  // One in a session's folder runs that session's branch: say whose; with all projects, also which.
  const label = (p: Process) => {
    const session = p.sessionId && sessions.find((s) => s.id === p.sessionId)
    const project = all && projects.find((x) => x.id === p.projectId)
    return [project && project.name, p.name, session && session.title]
      .filter(Boolean)
      .join(" · ")
  }
  const served = new Set(
    own.filter((p) => p.status === "running").flatMap((p) => p.ports)
  )
  const mentioned = mine
    ? mentionedPorts(messages).filter((p) => !served.has(p))
    : []
  const valid =
    /^\d{1,5}$/.test(port) && Number(port) > 0 && Number(port) <= 65535

  return (
    <Block title={t("details.apps")}>
      {own.length > 0 && (
        <ul className="flex flex-col gap-1">
          {own.map((p) =>
            p.status === "running" && p.ports.length > 0 ? (
              p.ports.map((listening) => (
                <li key={`${p.id}-${listening}`}>
                  <AppLink
                    workerId={p.workerId}
                    port={listening}
                    label={label(p)}
                  />
                </li>
              ))
            ) : (
              <li
                key={p.id}
                className="flex items-center gap-2 px-1 py-1 text-xs text-muted-foreground"
              >
                <ProcessDot status={p.status} />
                <span className="font-medium text-foreground">{label(p)}</span>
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
        <ul className="flex flex-col gap-1">
          {mentioned.map((p) => (
            <li key={p}>
              <AppLink workerId={workerId} port={p} />
            </li>
          ))}
        </ul>
      )}
      {own.length === 0 && mentioned.length === 0 && (
        <p className="text-xs text-muted-foreground">{t("details.appsHint")}</p>
      )}
      {!mine ? null : asking ? (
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
      ) : (
        <button
          type="button"
          onClick={() => setAsking(true)}
          className="flex items-center gap-1.5 self-start rounded-md px-1 py-0.5 text-xs text-muted-foreground hover:text-foreground"
        >
          <Plus className="size-3.5" />
          {t("details.otherPort")}
        </button>
      )}
    </Block>
  )
}

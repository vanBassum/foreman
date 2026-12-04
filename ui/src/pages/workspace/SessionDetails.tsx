import { useState, type ReactNode } from "react"
import {
  AppWindow,
  CircleCheck,
  ExternalLink,
  FolderGit2,
  GitBranch,
} from "lucide-react"
import { useTranslation } from "react-i18next"

import { Badge } from "@/components/ui/badge"
import { Button } from "@/components/ui/button"
import { Input } from "@/components/ui/input"

import { appUrl, mentionedPorts } from "./apps"
import { ProcessDot } from "./ProcessBits"

import type { Message, Session } from "./model"
import { StartedBy, StatusBadge, useClockTime, useTimeAgo } from "./SessionBits"
import { useWorkspace } from "./WorkspaceProvider"

/** How many of the agent's last steps the activity list shows. */
const ACTIVITY = 8

/* -------------------------------------------------------------------------- */
/*  Beside a session, when there is room: its project and repositories, where */
/*  and since when it runs, and what the agent did last.                      */
/* -------------------------------------------------------------------------- */

function Block({
  title,
  count,
  children,
}: {
  title: string
  count?: number
  children: ReactNode
}) {
  return (
    <section className="flex flex-col gap-2 border-b px-4 py-3 last:border-b-0">
      <h3 className="flex items-center gap-2 text-sm font-semibold">
        {title}
        {count !== undefined && <Badge variant="secondary">{count}</Badge>}
      </h3>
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

export function SessionDetails({
  session,
  messages,
}: {
  session: Session
  messages: Message[]
}) {
  const { t } = useTranslation()
  const { projects, checkouts, workers } = useWorkspace()
  const clock = useClockTime()
  const ago = useTimeAgo()
  const project = projects.find((p) => p.id === session.projectId)
  const checkout = checkouts.find((c) => c.id === session.checkoutId)
  const worker = workers.find(
    (w) => w.id === (checkout?.workerId ?? session.workerId)
  )
  const activity = messages
    .filter((m) => m.author.kind === "agent")
    .flatMap((m) => m.steps.map((step) => ({ step, at: m.createdAt })))
    .slice(-ACTIVITY)
    .reverse()

  return (
    <aside
      aria-label={t("details.title")}
      className="hidden w-72 shrink-0 flex-col overflow-y-auto border-l @4xl:flex"
    >
      <Block title={t("details.project")}>
        <p className="truncate text-sm font-medium">{project?.name}</p>
      </Block>

      <Block
        title={t("details.repositories")}
        count={project?.repositories.length ?? 0}
      >
        {project?.repositories.length ? (
          <ul className="flex flex-col gap-2">
            {project.repositories.map((r) => (
              <li key={r.id} className="flex items-center gap-2 text-xs">
                <FolderGit2 className="size-4 shrink-0 text-muted-foreground" />
                <span className="min-w-0 flex-1">
                  <span className="block truncate font-medium">{r.name}</span>
                  <span
                    className="block truncate text-muted-foreground"
                    title={r.url}
                  >
                    {r.url}
                  </span>
                </span>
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
        <Row label={t("details.status")}>
          <StatusBadge status={session.status} />
        </Row>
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
      </Block>

      {worker && (
        <Apps workerId={worker.id} sessionId={session.id} messages={messages} />
      )}

      <Block title={t("details.activity")}>
        {activity.length ? (
          <ul className="flex flex-col gap-2">
            {activity.map((a, i) => (
              <li key={i} className="flex items-center gap-2 text-xs">
                <CircleCheck className="size-4 shrink-0 text-primary" />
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
    </aside>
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
 * The apps of the session, opened through Foreman in a new tab: what its
 * processes listen on (the daemon reads their addresses from their output),
 * the localhost addresses the agent mentioned, and any other port.
 */
function Apps({
  workerId,
  sessionId,
  messages,
}: {
  workerId: string
  sessionId: string
  messages: Message[]
}) {
  const { t } = useTranslation()
  const { processes } = useWorkspace()
  const [port, setPort] = useState("")
  const own = processes.filter((p) => p.sessionId === sessionId)
  const served = new Set(
    own.filter((p) => p.status === "running").flatMap((p) => p.ports)
  )
  const mentioned = mentionedPorts(messages).filter((p) => !served.has(p))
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
                    label={p.name}
                  />
                </li>
              ))
            ) : (
              <li
                key={p.id}
                className="flex items-center gap-2 px-1 py-1 text-xs text-muted-foreground"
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
        <ul className="flex flex-col gap-1">
          {mentioned.map((p) => (
            <li key={p}>
              <AppLink workerId={workerId} port={p} />
            </li>
          ))}
        </ul>
      )}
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
          value={port}
          onChange={(e) => setPort(e.target.value.trim())}
          inputMode="numeric"
          placeholder={t("details.port")}
          aria-label={t("details.port")}
          className="h-7 font-mono text-xs"
        />
        <Button type="submit" size="sm" variant="outline" disabled={!valid}>
          {t("details.open")}
        </Button>
      </form>
      <p className="text-xs text-muted-foreground">{t("details.appsHint")}</p>
    </Block>
  )
}

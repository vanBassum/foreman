import { FolderGit2, MessagesSquare, Plus } from "lucide-react"
import { useTranslation } from "react-i18next"
import { Link } from "react-router-dom"

import { PageBody, Section } from "@/components/Page"
import { Button } from "@/components/ui/button"
import { cn } from "@/lib/utils"
import type { Session, SessionStatus } from "@/pages/workspace/model"
import { StatusDot } from "@/pages/workspace/SessionBits"
import { byRecentActivity } from "@/pages/workspace/sessionList"
import { useWorkspace } from "@/pages/workspace/WorkspaceProvider"

import { EmptyState } from "./EmptyState"
import { GoalDot, GoalProgress, isClosed } from "./ProjectGoals"
import { useProject } from "./ProjectLayout"
import { SessionTable } from "./SessionTable"

/* -------------------------------------------------------------------------- */
/*  A project at a glance: how many sessions are busy and how, the ones to    */
/*  look at first, and the goals still open. The tabs hold the rest.          */
/* -------------------------------------------------------------------------- */

/** Sessions shown here; the Sessions tab has them all. */
const SESSIONS_SHOWN = 6

/** The ones that need someone first, then the busy ones, then the most recent. */
const ATTENTION: SessionStatus[] = ["waiting", "failed", "running", "queued"]

function attentionOrder(a: Session, b: Session) {
  const rank = (s: Session) => {
    const i = ATTENTION.indexOf(s.status)
    return i < 0 ? ATTENTION.length : i
  }
  return rank(a) - rank(b) || byRecentActivity(a, b)
}

function Stat({
  label,
  value,
  to,
  status,
}: {
  label: string
  value: number
  to: string
  status?: SessionStatus
}) {
  return (
    <Link
      to={to}
      className="flex flex-col gap-1 rounded-lg border px-3 py-2.5 transition-colors hover:bg-muted/50"
    >
      <span className="flex items-center gap-1.5 text-xs text-muted-foreground">
        {status && <StatusDot status={status} />}
        {label}
      </span>
      <span
        className={cn(
          "text-xl font-semibold tabular-nums",
          value === 0 && "text-muted-foreground"
        )}
      >
        {value}
      </span>
    </Link>
  )
}

export default function ProjectOverview() {
  const { t } = useTranslation()
  const project = useProject()
  const { goals, sessions, startNewSession } = useWorkspace()

  const own = sessions.filter((s) => s.projectId === project.id)
  const count = (status: SessionStatus) =>
    own.filter((s) => s.status === status).length
  const openGoals = goals.filter(
    (g) => g.projectId === project.id && !isClosed(g)
  )
  const shown = [...own].sort(attentionOrder).slice(0, SESSIONS_SHOWN)

  return (
    <PageBody>
      {project.repositories.length === 0 && (
        <div className="flex flex-wrap items-center gap-3 rounded-lg border bg-muted/30 px-3 py-2.5">
          <FolderGit2 className="size-4 shrink-0 text-muted-foreground" />
          <p className="min-w-0 flex-1 text-xs text-muted-foreground">
            {t("project.noRepositoriesHint")}
          </p>
          <Button variant="outline" size="sm" asChild>
            <Link to="settings/repositories">
              {t("projects.addRepository")}
            </Link>
          </Button>
        </div>
      )}

      <div className="grid grid-cols-2 gap-3 md:grid-cols-4">
        <Stat
          label={t("workspace.status.waiting")}
          value={count("waiting")}
          status="waiting"
          to="sessions?status=waiting"
        />
        <Stat
          label={t("workspace.status.running")}
          value={count("running")}
          status="running"
          to="sessions?status=running"
        />
        <Stat
          label={t("workspace.status.queued")}
          value={count("queued")}
          status="queued"
          to="sessions?status=queued"
        />
        <Stat
          label={t("project.openGoals")}
          value={openGoals.length}
          to="goals"
        />
      </div>

      <Section
        title={t("project.tabs.sessions")}
        description={t("project.overviewSessionsHint")}
        actions={
          own.length > SESSIONS_SHOWN && (
            <Button variant="ghost" size="sm" asChild>
              <Link to="sessions">
                {t("project.allSessions", { count: own.length })}
              </Link>
            </Button>
          )
        }
      >
        {own.length === 0 ? (
          <EmptyState
            icon={<MessagesSquare />}
            title={t("project.noSessionsTitle")}
            description={t("project.noSessions")}
          >
            <Button size="sm" onClick={() => startNewSession(project.id)}>
              <Plus />
              {t("workspace.newSession")}
            </Button>
          </EmptyState>
        ) : (
          <SessionTable sessions={shown} />
        )}
      </Section>

      <Section
        title={t("project.openGoals")}
        actions={
          <Button variant="ghost" size="sm" asChild>
            <Link to="goals">{t("project.allGoals")}</Link>
          </Button>
        }
      >
        {openGoals.length === 0 ? (
          <p className="text-xs text-muted-foreground">
            {t("project.noOpenGoals")}
          </p>
        ) : (
          <ul className="flex flex-col divide-y rounded-lg border">
            {openGoals.map((goal) => (
              <li
                key={goal.id}
                className="flex flex-wrap items-center gap-x-3 gap-y-1 px-3 py-2.5"
              >
                <span className="flex min-w-48 flex-1 items-center gap-2 text-sm">
                  <GoalDot status={goal.status} />
                  <span className="truncate">{goal.title}</span>
                </span>
                <GoalProgress goal={goal} />
              </li>
            ))}
          </ul>
        )}
      </Section>
    </PageBody>
  )
}

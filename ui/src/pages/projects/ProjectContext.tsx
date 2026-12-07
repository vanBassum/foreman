import type { ReactNode } from "react"
import { FolderGit2, Users } from "lucide-react"
import { useTranslation } from "react-i18next"
import { Link } from "react-router-dom"

import { cn } from "@/lib/utils"
import type { Project } from "@/pages/workspace/model"
import {
  EnvironmentDot,
  environmentHealth,
  environmentProcesses,
  ProcessDot,
} from "@/pages/workspace/ProcessBits"
import { AppLink } from "@/pages/workspace/SessionDetails"
import { useWorkspace } from "@/pages/workspace/WorkspaceProvider"

/* -------------------------------------------------------------------------- */
/*  Beside a project's sessions and goals: what it is set up with, where its  */
/*  apps run, and the workers its sessions can run on. Only what Foreman     */
/*  knows: no figures it does not have.                                       */
/* -------------------------------------------------------------------------- */

function Block({
  title,
  action,
  children,
}: {
  title: string
  action?: ReactNode
  children: ReactNode
}) {
  return (
    <section className="flex flex-col gap-2 px-4 py-4">
      <div className="flex items-center justify-between gap-2">
        <h2 className="text-xs font-medium text-muted-foreground">{title}</h2>
        {action}
      </div>
      {children}
    </section>
  )
}

function SmallLink({ to, children }: { to: string; children: ReactNode }) {
  return (
    <Link
      to={to}
      className="text-xs text-muted-foreground hover:text-foreground"
    >
      {children}
    </Link>
  )
}

function SetupBlock({ project }: { project: Project }) {
  const { t } = useTranslation()
  const people = project.members.length + 1
  return (
    <Block
      title={t("project.context.setup")}
      action={<SmallLink to="settings">{t("project.tabs.settings")}</SmallLink>}
    >
      <ul className="flex flex-col gap-1.5 text-sm">
        <li className="flex items-center gap-2">
          <FolderGit2 className="size-4 shrink-0 text-muted-foreground" />
          <Link to="settings/repositories" className="hover:underline">
            {t("projects.repositoryCount", {
              count: project.repositories.length,
            })}
          </Link>
        </li>
        <li className="flex items-center gap-2">
          <Users className="size-4 shrink-0 text-muted-foreground" />
          <Link to="settings/people" className="hover:underline">
            {t("project.peopleCount", { count: people })}
          </Link>
        </li>
      </ul>
    </Block>
  )
}

function EnvironmentBlock({ project }: { project: Project }) {
  const { t } = useTranslation()
  const { environments, processes, workers } = useWorkspace()
  const environment = environments.find((e) => e.projectId === project.id)
  const live = environmentProcesses(environment, processes)
  const health = environmentHealth(environment, live)
  const worker = workers.find((w) => w.id === environment?.workerId)

  return (
    <Block
      title={t("environment.title")}
      action={
        <SmallLink to="environment">{t("project.context.open")}</SmallLink>
      }
    >
      <p className="flex items-center gap-2 text-sm">
        <EnvironmentDot health={health} />
        {t(`environment.health.${health}`)}
        {worker && (
          <span className="truncate text-xs text-muted-foreground">
            {t("project.context.on", { worker: worker.name })}
          </span>
        )}
      </p>
      {live.length > 0 && (
        <ul className="flex flex-col gap-0.5">
          {live.map((p) =>
            p.status === "running" && p.ports.length > 0 ? (
              p.ports.map((port) => (
                <li key={`${p.id}-${port}`}>
                  <AppLink workerId={p.workerId} port={port} label={p.name} />
                </li>
              ))
            ) : (
              <li
                key={p.id}
                className="flex items-center gap-2 py-1 text-xs text-muted-foreground"
              >
                <ProcessDot status={p.status} />
                <span className="font-medium text-foreground">{p.name}</span>
                {t(
                  p.status === "running"
                    ? "details.processStarting"
                    : p.status === "failed"
                      ? "details.processFailed"
                      : "details.processStopped"
                )}
              </li>
            )
          )}
        </ul>
      )}
    </Block>
  )
}

/** The workers the project's sessions can run on: the user's own and those lent to it. */
function WorkersBlock({ project }: { project: Project }) {
  const { t } = useTranslation()
  const { workers } = useWorkspace()
  const usable = workers.filter(
    (w) => w.mine || project.lentWorkers.includes(w.id)
  )
  return (
    <Block title={t("project.context.workers")}>
      {usable.length === 0 ? (
        <p className="text-xs text-muted-foreground">
          {t("project.context.noWorkers")}
        </p>
      ) : (
        <ul className="flex flex-col gap-1.5">
          {usable.map((w) => {
            const limit = w.maxSessions ?? w.workerCapacity
            return (
              <li key={w.id} className="flex items-center gap-2 text-sm">
                <span
                  title={t(
                    w.online
                      ? "project.context.online"
                      : "workspace.workerOffline"
                  )}
                  className={cn(
                    "size-2 shrink-0 rounded-full",
                    w.online ? "bg-primary" : "bg-muted-foreground/40"
                  )}
                />
                <span className="min-w-0 flex-1 truncate">{w.name}</span>
                <span
                  className="shrink-0 text-xs text-muted-foreground tabular-nums"
                  title={t("project.context.slotsHint")}
                >
                  {w.online
                    ? limit
                      ? t("project.context.slots", {
                          active: w.activeSessions,
                          limit,
                        })
                      : t("project.context.active", {
                          count: w.activeSessions,
                        })
                    : t("project.context.offline")}
                </span>
              </li>
            )
          })}
        </ul>
      )}
    </Block>
  )
}

export function ProjectContext({
  project,
  className,
}: {
  project: Project
  className?: string
}) {
  const { t } = useTranslation()
  return (
    <aside
      aria-label={t("project.context.title")}
      className={cn("flex flex-col divide-y overflow-y-auto", className)}
    >
      <EnvironmentBlock project={project} />
      <WorkersBlock project={project} />
      <SetupBlock project={project} />
    </aside>
  )
}

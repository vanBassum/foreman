import { useTranslation } from "react-i18next"
import { FolderGit2, LayoutGrid, Plus, Users } from "lucide-react"
import { Link } from "react-router-dom"

import { Notice } from "@/components/QueryView"
import { PageBody, PageHeader } from "@/components/Page"
import { Button } from "@/components/ui/button"
import { formatRelative } from "@/lib/format"
import type { Project, Session } from "@/pages/workspace/model"
import { StatusDot } from "@/pages/workspace/SessionBits"
import { useWorkspace } from "@/pages/workspace/WorkspaceProvider"

import { EmptyState } from "./EmptyState"

/* -------------------------------------------------------------------------- */
/*  All projects at a glance, one tile each: what needs you, what runs, and  */
/*  when it last moved. A tile opens the project; managing it happens there. */
/* -------------------------------------------------------------------------- */

export default function ProjectsOverview() {
  const { t } = useTranslation()
  const { loaded, failed, projects, sessions, startNewProject } = useWorkspace()

  return (
    <>
      <PageHeader
        icon={<LayoutGrid />}
        title={t("projects.title")}
        description={t("projects.description")}
      >
        <Button size="sm" onClick={startNewProject}>
          <Plus />
          {t("projects.new")}
        </Button>
      </PageHeader>
      <PageBody>
        {failed ? (
          <Notice tone="error">{t("common.error")}</Notice>
        ) : !loaded ? (
          <Notice>{t("common.loading")}</Notice>
        ) : projects.length === 0 ? (
          <EmptyState
            icon={<FolderGit2 />}
            title={t("projects.emptyTitle")}
            description={t("projects.empty")}
          >
            <Button size="sm" onClick={startNewProject}>
              <Plus />
              {t("projects.new")}
            </Button>
          </EmptyState>
        ) : (
          <ul className="grid gap-3 sm:grid-cols-2 xl:grid-cols-3">
            {projects.map((project) => (
              <li key={project.id}>
                <ProjectTile
                  project={project}
                  sessions={sessions.filter((s) => s.projectId === project.id)}
                />
              </li>
            ))}
          </ul>
        )}
      </PageBody>
    </>
  )
}

function ProjectTile({
  project,
  sessions,
}: {
  project: Project
  sessions: Session[]
}) {
  const { t } = useTranslation()
  const { goals } = useWorkspace()
  const shared = project.members.length > 0 || !project.mine
  const Icon = shared ? Users : FolderGit2
  const waiting = sessions.filter((s) => s.status === "waiting").length
  const running = sessions.filter((s) => s.status === "running").length
  const openGoals = goals.filter(
    (g) =>
      g.projectId === project.id &&
      (g.status === "open" || g.status === "inProgress")
  ).length
  // Sessions come most recently changed first.
  const latest = sessions[0]

  return (
    <Link
      to={`/projects/${project.id}`}
      className="flex h-full flex-col gap-3 rounded-lg border p-3 transition-colors hover:bg-muted/50 focus-visible:ring-[3px] focus-visible:ring-ring/50 focus-visible:outline-none"
    >
      <div className="flex items-start gap-3">
        <span className="flex size-8 shrink-0 items-center justify-center rounded-md bg-muted text-muted-foreground [&_svg]:size-4">
          <Icon />
        </span>
        <div className="flex min-w-0 flex-1 flex-col">
          <span className="truncate text-sm font-medium">{project.name}</span>
          <span className="truncate text-xs text-muted-foreground">
            {project.mine
              ? t("projects.repositoryCount", {
                  count: project.repositories.length,
                })
              : t("projects.sharedBy", { name: project.owner.name })}
          </span>
        </div>
        {waiting > 0 && (
          <span className="shrink-0 rounded-full bg-attention px-2 py-0.5 text-[10px] font-semibold text-white">
            {t("workspace.waitingCount", { count: waiting })}
          </span>
        )}
      </div>

      <div className="mt-auto flex flex-wrap items-center gap-x-3 gap-y-1 text-xs text-muted-foreground">
        <span>{t("project.sessionCount", { count: sessions.length })}</span>
        {running > 0 && (
          <span className="inline-flex items-center gap-1.5">
            <StatusDot status="running" />
            {t("project.runningCount", { count: running })}
          </span>
        )}
        <span>{t("project.openGoalCount", { count: openGoals })}</span>
        {latest && (
          <span className="ml-auto">{formatRelative(latest.updatedAt)}</span>
        )}
      </div>
    </Link>
  )
}

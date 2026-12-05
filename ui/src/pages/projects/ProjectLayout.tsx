import { Suspense, useState } from "react"
import { useTranslation } from "react-i18next"
import { useQueryClient } from "@tanstack/react-query"
import {
  Ellipsis,
  FolderGit2,
  LogOut,
  Pencil,
  Plus,
  Trash2,
  Users,
} from "lucide-react"
import {
  Navigate,
  NavLink,
  Outlet,
  useNavigate,
  useOutletContext,
  useParams,
} from "react-router-dom"
import { toast } from "sonner"

import { ConfirmDialog } from "@/components/ConfirmDialog"
import { PageBar } from "@/components/Page"
import { Notice } from "@/components/QueryView"
import { Button } from "@/components/ui/button"
import { Dialog } from "@/components/ui/dialog"
import {
  DropdownMenu,
  DropdownMenuContent,
  DropdownMenuItem,
  DropdownMenuSeparator,
  DropdownMenuTrigger,
} from "@/components/ui/dropdown-menu"
import type { TranslationKey } from "@/i18n"
import { cn } from "@/lib/utils"
import {
  deleteProject,
  removeMember,
  WORKSPACE_KEY,
} from "@/pages/workspace/api"
import type { Project } from "@/pages/workspace/model"
import { useWorkspace } from "@/pages/workspace/WorkspaceProvider"
import { useAuth } from "@/providers/AuthProvider"

import { ProjectForm } from "./ProjectForms"

/* -------------------------------------------------------------------------- */
/*  One project, everything about it in one place: a header with what it is  */
/*  and what you can do to it, and its parts as tabs below. Its sessions,    */
/*  goals, repositories and people are managed here, and nowhere else.       */
/* -------------------------------------------------------------------------- */

/** The project the tabs below the header show. */
export function useProject(): Project {
  return useOutletContext<Project>()
}

const TABS: { to: string; labelKey: TranslationKey; end?: boolean }[] = [
  { to: "", labelKey: "project.tabs.overview", end: true },
  { to: "repositories", labelKey: "project.tabs.repositories" },
  { to: "people", labelKey: "project.tabs.people" },
  { to: "environment", labelKey: "project.tabs.environment" },
]

export default function ProjectLayout() {
  const { t } = useTranslation()
  const { projectId } = useParams()
  const { user } = useAuth()
  const navigate = useNavigate()
  const queryClient = useQueryClient()
  const { loaded, projects, sessions, startNewSession } = useWorkspace()
  const [renaming, setRenaming] = useState(false)
  const [removing, setRemoving] = useState(false)

  const project = projects.find((p) => p.id === projectId)
  if (!project) return loaded ? <Navigate to="/projects" replace /> : null

  const shared = project.members.length > 0 || !project.mine
  const Icon = shared ? Users : FolderGit2
  const counts: Record<string, number> = {
    repositories: project.repositories.length,
    people: project.members.length + 1,
  }
  const sessionCount = sessions.filter((s) => s.projectId === project.id).length

  const remove = async () => {
    try {
      if (project.mine) await deleteProject(project.id)
      else await removeMember(project.id, user?.id ?? "")
    } catch {
      toast.error(t("common.error"))
      return
    }
    setRemoving(false)
    navigate("/projects", { replace: true })
    await queryClient.invalidateQueries({ queryKey: WORKSPACE_KEY })
  }

  return (
    <>
      <PageBar className="gap-3">
        <span className="flex size-8 shrink-0 items-center justify-center rounded-md bg-muted text-muted-foreground [&_svg]:size-4">
          <Icon />
        </span>
        <div className="flex min-w-0 flex-1 flex-col">
          <h1 className="truncate text-sm font-semibold">{project.name}</h1>
          <p className="truncate text-xs text-muted-foreground">
            {[
              project.mine
                ? shared
                  ? t("project.sharedByYou")
                  : t("project.private")
                : t("projects.sharedBy", { name: project.owner.name }),
              t("project.sessionCount", { count: sessionCount }),
            ].join(" · ")}
          </p>
        </div>
        <div className="flex items-center gap-2">
          <Button size="sm" onClick={() => startNewSession(project.id)}>
            <Plus />
            <span className="max-sm:sr-only">{t("workspace.newSession")}</span>
          </Button>
          <DropdownMenu>
            <DropdownMenuTrigger asChild>
              <Button
                variant="outline"
                size="icon-sm"
                aria-label={t("project.actions")}
                title={t("project.actions")}
              >
                <Ellipsis />
              </Button>
            </DropdownMenuTrigger>
            <DropdownMenuContent align="end" className="min-w-44">
              {project.mine ? (
                <>
                  <DropdownMenuItem onClick={() => setRenaming(true)}>
                    <Pencil />
                    {t("projects.rename")}
                  </DropdownMenuItem>
                  <DropdownMenuSeparator />
                  <DropdownMenuItem
                    variant="destructive"
                    onClick={() => setRemoving(true)}
                  >
                    <Trash2 />
                    {t("projects.delete")}
                  </DropdownMenuItem>
                </>
              ) : (
                <DropdownMenuItem
                  variant="destructive"
                  onClick={() => setRemoving(true)}
                >
                  <LogOut />
                  {t("projects.leaveProject")}
                </DropdownMenuItem>
              )}
            </DropdownMenuContent>
          </DropdownMenu>
        </div>
      </PageBar>

      {/* The project's parts; on a phone the row scrolls sideways if it must. */}
      <nav
        aria-label={t("project.sections")}
        className="flex shrink-0 gap-1 overflow-x-auto border-b px-2 sm:px-3"
      >
        {TABS.map(({ to, labelKey, end }) => (
          <NavLink
            key={labelKey}
            to={to}
            end={end}
            className={({ isActive }) =>
              cn(
                "relative inline-flex h-10 shrink-0 items-center gap-1.5 px-2 text-xs font-medium whitespace-nowrap text-muted-foreground transition-colors hover:text-foreground",
                "after:absolute after:inset-x-1 after:bottom-0 after:h-0.5 after:rounded-full after:bg-foreground after:opacity-0",
                isActive && "text-foreground after:opacity-100"
              )
            }
          >
            {t(labelKey)}
            {to in counts && (
              <span className="rounded-full bg-muted px-1.5 text-[10px] text-muted-foreground tabular-nums">
                {counts[to]}
              </span>
            )}
          </NavLink>
        ))}
      </nav>

      <Suspense fallback={<Notice>{t("common.loading")}</Notice>}>
        <Outlet context={project} />
      </Suspense>

      <Dialog
        open={renaming}
        onOpenChange={(open) => !open && setRenaming(false)}
      >
        {renaming && (
          <ProjectForm
            project={project}
            onCancel={() => setRenaming(false)}
            onDone={() => setRenaming(false)}
          />
        )}
      </Dialog>

      {removing && (
        <ConfirmDialog
          open
          title={t(project.mine ? "projects.delete" : "projects.leaveProject")}
          description={t(
            project.mine ? "projects.deleteConfirm" : "projects.leaveConfirm",
            { name: project.name }
          )}
          confirmLabel={t(project.mine ? "projects.delete" : "projects.leave")}
          onCancel={() => setRemoving(false)}
          onConfirm={remove}
        />
      )}
    </>
  )
}

import { useState } from "react"
import {
  FolderGit2,
  LogOut,
  Pencil,
  Server,
  Settings2,
  Trash2,
  Users,
} from "lucide-react"
import { useQueryClient } from "@tanstack/react-query"
import { useTranslation } from "react-i18next"
import { NavLink, Outlet, useNavigate } from "react-router-dom"
import { toast } from "sonner"

import { ConfirmDialog } from "@/components/ConfirmDialog"
import { PageBody, Section } from "@/components/Page"
import { Button, buttonVariants } from "@/components/ui/button"
import { Dialog } from "@/components/ui/dialog"
import type { TranslationKey } from "@/i18n"
import { cn } from "@/lib/utils"
import {
  deleteProject,
  removeMember,
  WORKSPACE_KEY,
} from "@/pages/workspace/api"
import { useAuth } from "@/providers/AuthProvider"

import { ProjectForm } from "./ProjectForms"
import { useProject } from "./ProjectLayout"

/* -------------------------------------------------------------------------- */
/*  What a project is set up with, and rarely changes: its name, its          */
/*  repositories, the people it is shared with and the runners shared in it.  */
/* -------------------------------------------------------------------------- */

const PAGES: { to: string; labelKey: TranslationKey; icon: typeof Users }[] = [
  { to: "", labelKey: "project.settings.general", icon: Settings2 },
  {
    to: "repositories",
    labelKey: "project.tabs.repositories",
    icon: FolderGit2,
  },
  { to: "people", labelKey: "project.tabs.people", icon: Users },
  { to: "runners", labelKey: "project.tabs.runners", icon: Server },
]

export default function ProjectSettings() {
  const { t } = useTranslation()
  const project = useProject()

  return (
    // On a phone the pages are a row above the page, scrolling sideways.
    <div className="flex min-h-0 flex-1 flex-col md:flex-row">
      <nav
        aria-label={t("project.tabs.settings")}
        className="flex shrink-0 gap-1 overflow-x-auto border-b p-2 md:w-48 md:flex-col md:border-r md:border-b-0 md:p-3"
      >
        {PAGES.map(({ to, labelKey, icon: Icon }) => (
          <NavLink
            key={labelKey}
            to={to}
            end={to === ""}
            className={({ isActive }) =>
              cn(
                buttonVariants({ variant: isActive ? "secondary" : "ghost" }),
                "shrink-0 justify-start",
                isActive && "font-medium"
              )
            }
          >
            <Icon />
            {t(labelKey)}
          </NavLink>
        ))}
      </nav>
      <div className="flex min-h-0 min-w-0 flex-1 flex-col">
        <Outlet context={project} />
      </div>
    </div>
  )
}

/** The project's name, and the way out: delete it (owner) or leave it (member). */
export function ProjectGeneral() {
  const { t } = useTranslation()
  const project = useProject()
  const { user } = useAuth()
  const navigate = useNavigate()
  const queryClient = useQueryClient()
  const [renaming, setRenaming] = useState(false)
  const [removing, setRemoving] = useState(false)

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
    <PageBody>
      <Section title={t("project.settings.name")}>
        <div className="flex items-center gap-3">
          <p className="min-w-0 flex-1 truncate text-sm">{project.name}</p>
          {project.mine && (
            <Button
              variant="outline"
              size="sm"
              onClick={() => setRenaming(true)}
            >
              <Pencil />
              {t("projects.rename")}
            </Button>
          )}
        </div>
        {!project.mine && (
          <p className="text-xs text-muted-foreground">
            {t("projects.sharedBy", { name: project.owner.name })}
          </p>
        )}
      </Section>

      <Section
        title={t("project.settings.danger")}
        description={t(
          project.mine
            ? "project.settings.deleteHint"
            : "project.settings.leaveHint"
        )}
      >
        <div>
          <Button
            variant="outline"
            size="sm"
            className="text-destructive"
            onClick={() => setRemoving(true)}
          >
            {project.mine ? <Trash2 /> : <LogOut />}
            {t(project.mine ? "projects.delete" : "projects.leaveProject")}
          </Button>
        </div>
      </Section>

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
    </PageBody>
  )
}

import { useState } from "react"
import { LogOut, Pencil, Trash2 } from "lucide-react"
import { useQueryClient } from "@tanstack/react-query"
import { useTranslation } from "react-i18next"
import { useNavigate } from "react-router-dom"
import { toast } from "sonner"

import { ConfirmDialog } from "@/components/ConfirmDialog"
import { PageBody, Section } from "@/components/Page"
import { Button } from "@/components/ui/button"
import { Dialog } from "@/components/ui/dialog"
import {
  deleteProject,
  removeMember,
  WORKSPACE_KEY,
} from "@/pages/workspace/api"
import { useAuth } from "@/providers/AuthProvider"

import { ProjectForm } from "./ProjectForms"
import { useProject } from "./ProjectLayout"

/** The project's name, and the way out: delete it (owner) or leave it (member). */
export default function ProjectGeneral() {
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

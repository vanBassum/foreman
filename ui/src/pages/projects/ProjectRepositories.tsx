import { useState } from "react"
import { useTranslation } from "react-i18next"
import { useQueryClient } from "@tanstack/react-query"
import { FolderGit2, Pencil, Plus, Trash2 } from "lucide-react"
import { toast } from "sonner"

import { ConfirmDialog } from "@/components/ConfirmDialog"
import { DataTable, REVEAL_ON_HOVER, type Column } from "@/components/DataTable"
import { PageBody, Section } from "@/components/Page"
import { Button } from "@/components/ui/button"
import { Dialog } from "@/components/ui/dialog"
import { cn } from "@/lib/utils"
import { deleteRepository, WORKSPACE_KEY } from "@/pages/workspace/api"
import type { Repository } from "@/pages/workspace/model"

import { EmptyState } from "./EmptyState"
import { RepositoryForm } from "./ProjectForms"
import { useProject } from "./ProjectLayout"

/**
 * The project's git repositories. A session works in all of them at once,
 * each in its own subfolder. Everyone in the project may add and change them.
 */
export default function ProjectRepositories() {
  const { t } = useTranslation()
  const project = useProject()
  const queryClient = useQueryClient()
  const [editing, setEditing] = useState<Repository | "new" | null>(null)
  const [removing, setRemoving] = useState<Repository | null>(null)

  const columns: Column<Repository>[] = [
    {
      id: "name",
      header: t("projects.repositoryName"),
      cellClassName: "py-1.5 whitespace-normal",
      cell: (r) => (
        <span className="flex min-w-0 flex-col">
          <span className="font-mono font-medium">{r.name}/</span>
          {/* On a phone the URL goes under the folder instead of beside it. */}
          <span className="font-mono text-xs break-all text-muted-foreground md:hidden">
            {r.url}
          </span>
        </span>
      ),
    },
    {
      id: "url",
      header: t("projects.repositoryUrl"),
      className: "hidden md:table-cell",
      cellClassName:
        "font-mono text-xs whitespace-normal break-all text-muted-foreground",
      cell: (r) => r.url,
    },
    {
      id: "actions",
      className: "w-px",
      cellClassName: "py-1 text-right",
      cell: (r) => (
        <div className={cn("flex justify-end gap-1", REVEAL_ON_HOVER)}>
          <Button
            variant="ghost"
            size="icon-sm"
            title={t("projects.editRepository")}
            aria-label={t("projects.editRepository")}
            onClick={() => setEditing(r)}
          >
            <Pencil />
          </Button>
          <Button
            variant="ghost"
            size="icon-sm"
            title={t("projects.removeRepository")}
            aria-label={t("projects.removeRepository")}
            onClick={() => setRemoving(r)}
          >
            <Trash2 />
          </Button>
        </div>
      ),
    },
  ]

  return (
    <PageBody>
      <Section
        title={t("project.tabs.repositories")}
        description={t("projects.repositoriesHint")}
        actions={
          project.repositories.length > 0 && (
            <Button size="sm" onClick={() => setEditing("new")}>
              <Plus />
              {t("projects.addRepository")}
            </Button>
          )
        }
      >
        {project.repositories.length === 0 ? (
          <EmptyState
            icon={<FolderGit2 />}
            title={t("projects.noRepositoriesTitle")}
            description={t("projects.noRepositories")}
          >
            <Button size="sm" onClick={() => setEditing("new")}>
              <Plus />
              {t("projects.addRepository")}
            </Button>
          </EmptyState>
        ) : (
          <DataTable
            framed
            columns={columns}
            rows={project.repositories}
            rowKey={(r) => r.id}
          />
        )}
      </Section>

      <Dialog
        open={editing !== null}
        onOpenChange={(open) => !open && setEditing(null)}
      >
        {editing !== null && (
          <RepositoryForm
            project={project}
            repository={editing === "new" ? null : editing}
            onDone={() => setEditing(null)}
          />
        )}
      </Dialog>

      {removing && (
        <ConfirmDialog
          open
          title={t("projects.removeRepository")}
          description={t("projects.removeRepositoryConfirm", {
            name: removing.name,
          })}
          confirmLabel={t("projects.remove")}
          onCancel={() => setRemoving(null)}
          onConfirm={async () => {
            await deleteRepository(removing.id).then(
              () => queryClient.invalidateQueries({ queryKey: WORKSPACE_KEY }),
              () => toast.error(t("common.error"))
            )
            setRemoving(null)
          }}
        />
      )}
    </PageBody>
  )
}

import { useState } from "react"
import { useTranslation } from "react-i18next"
import { useMutation, useQueryClient } from "@tanstack/react-query"
import { toast } from "sonner"

import { ConfirmDialog } from "@/components/ConfirmDialog"
import { DataTable, type Column } from "@/components/DataTable"
import { Notice, QueryView } from "@/components/QueryView"
import { PageBody, PageHeader, Section } from "@/components/Page"
import { Button } from "@/components/ui/button"
import {
  Dialog,
  DialogContent,
  DialogDescription,
  DialogFooter,
  DialogHeader,
  DialogTitle,
} from "@/components/ui/dialog"
import {
  Field,
  FieldDescription,
  FieldError,
  FieldGroup,
  FieldLabel,
} from "@/components/ui/field"
import { Input } from "@/components/ui/input"
import type { TranslationKey } from "@/i18n"
import { ApiError } from "@/lib/api"
import {
  addRepository,
  createProject,
  deleteProject,
  deleteRepository,
  renameProject,
  updateRepository,
  useWorkspaceQuery,
  WORKSPACE_KEY,
} from "@/pages/workspace/api"
import type { Project, Repository } from "@/pages/workspace/model"

/** What is open: a dialog to create or rename a project, or to add or edit a repository. */
type Editing =
  | { kind: "project"; project: Project | null }
  | { kind: "repository"; project: Project; repository: Repository | null }

type Deleting =
  | { kind: "project"; project: Project }
  | { kind: "repository"; repository: Repository }

/** The API's refusals a form shows at its field, by their code. */
const FORM_ERRORS: Partial<Record<string, TranslationKey>> = {
  name_in_use: "projects.nameInUse",
  repository_name_in_use: "projects.repositoryNameInUse",
  repository_name_invalid: "projects.repositoryNameInvalid",
  url_invalid: "projects.urlInvalid",
}

/**
 * The user's own projects, each with its git repositories: nobody else sees
 * them. A session works in all repositories of its project at once.
 */
export default function ProjectsPage() {
  const { t } = useTranslation()
  const queryClient = useQueryClient()
  const workspace = useWorkspaceQuery()
  const [editing, setEditing] = useState<Editing | null>(null)
  const [deleting, setDeleting] = useState<Deleting | null>(null)

  const remove = useMutation({
    mutationFn: (target: Deleting) =>
      target.kind === "project"
        ? deleteProject(target.project.id)
        : deleteRepository(target.repository.id),
    onSettled: () => queryClient.invalidateQueries({ queryKey: WORKSPACE_KEY }),
    onError: () => toast.error(t("common.error")),
  })

  const repositoryColumns = (project: Project): Column<Repository>[] => [
    {
      id: "name",
      header: t("projects.repositoryName"),
      cell: (r) => <span className="font-mono font-medium">{r.name}/</span>,
    },
    {
      id: "url",
      header: t("projects.repositoryUrl"),
      className: "hidden md:table-cell",
      cellClassName: "font-mono text-xs text-muted-foreground",
      cell: (r) => r.url,
    },
    {
      id: "actions",
      cellClassName: "py-1 text-right",
      cell: (r) => (
        <div className="flex justify-end gap-2">
          <Button
            variant="outline"
            size="sm"
            onClick={() =>
              setEditing({ kind: "repository", project, repository: r })
            }
          >
            {t("projects.edit")}
          </Button>
          <Button
            variant="outline"
            size="sm"
            disabled={remove.isPending}
            onClick={() => setDeleting({ kind: "repository", repository: r })}
          >
            {t("projects.remove")}
          </Button>
        </div>
      ),
    },
  ]

  return (
    <>
      <PageHeader
        title={t("projects.title")}
        description={t("projects.description")}
      >
        <Button
          size="sm"
          onClick={() => setEditing({ kind: "project", project: null })}
        >
          {t("projects.new")}
        </Button>
      </PageHeader>
      <PageBody>
        <QueryView
          query={{ data: workspace.data?.projects, isError: workspace.isError }}
          empty={t("projects.empty")}
        >
          {(projects) =>
            projects.map((project) => (
              <Section
                key={project.id}
                title={project.name}
                description={t("projects.repositoryCount", {
                  count: project.repositories.length,
                })}
                actions={
                  <div className="flex gap-2">
                    <Button
                      size="sm"
                      onClick={() =>
                        setEditing({
                          kind: "repository",
                          project,
                          repository: null,
                        })
                      }
                    >
                      {t("projects.addRepository")}
                    </Button>
                    <Button
                      variant="outline"
                      size="sm"
                      onClick={() => setEditing({ kind: "project", project })}
                    >
                      {t("projects.rename")}
                    </Button>
                    <Button
                      variant="outline"
                      size="sm"
                      disabled={remove.isPending}
                      onClick={() => setDeleting({ kind: "project", project })}
                    >
                      {t("projects.delete")}
                    </Button>
                  </div>
                }
              >
                {project.repositories.length === 0 ? (
                  <Notice className="rounded-lg border p-4">
                    {t("projects.noRepositories")}
                  </Notice>
                ) : (
                  <DataTable
                    framed
                    columns={repositoryColumns(project)}
                    rows={project.repositories}
                    rowKey={(r) => r.id}
                  />
                )}
              </Section>
            ))
          }
        </QueryView>
      </PageBody>

      <Dialog
        open={editing !== null}
        onOpenChange={(open) => !open && setEditing(null)}
      >
        {editing?.kind === "project" && (
          <ProjectForm
            project={editing.project}
            onDone={() => setEditing(null)}
          />
        )}
        {editing?.kind === "repository" && (
          <RepositoryForm
            project={editing.project}
            repository={editing.repository}
            onDone={() => setEditing(null)}
          />
        )}
      </Dialog>

      {deleting && (
        <ConfirmDialog
          open
          title={t(
            deleting.kind === "project"
              ? "projects.delete"
              : "projects.removeRepository"
          )}
          description={
            deleting.kind === "project"
              ? t("projects.deleteConfirm", { name: deleting.project.name })
              : t("projects.removeRepositoryConfirm", {
                  name: deleting.repository.name,
                })
          }
          confirmLabel={t(
            deleting.kind === "project" ? "projects.delete" : "projects.remove"
          )}
          onCancel={() => setDeleting(null)}
          onConfirm={async () => {
            await remove.mutateAsync(deleting).catch(() => {})
            setDeleting(null)
          }}
        />
      )}
    </>
  )
}

function useSave<T>(save: () => Promise<T>, onDone: () => void) {
  const queryClient = useQueryClient()
  const mutation = useMutation({
    mutationFn: save,
    onSuccess: () => {
      void queryClient.invalidateQueries({ queryKey: WORKSPACE_KEY })
      onDone()
    },
  })
  const code = mutation.error instanceof ApiError ? mutation.error.code : null
  return { mutation, fieldError: code ? FORM_ERRORS[code] : undefined }
}

/** Creates a project, or renames one. Mounted per opening. */
function ProjectForm({
  project,
  onDone,
}: {
  project: Project | null
  onDone: () => void
}) {
  const { t } = useTranslation()
  const [name, setName] = useState(project?.name ?? "")
  const { mutation, fieldError } = useSave(
    () =>
      project
        ? renameProject(project.id, name.trim())
        : createProject(name.trim()),
    onDone
  )

  return (
    <DialogContent>
      <form
        className="flex flex-col gap-4"
        onSubmit={(e) => {
          e.preventDefault()
          if (name.trim()) mutation.mutate()
        }}
      >
        <DialogHeader>
          <DialogTitle>
            {t(project ? "projects.rename" : "projects.new")}
          </DialogTitle>
          <DialogDescription>{t("projects.formDescription")}</DialogDescription>
        </DialogHeader>
        <Field data-invalid={fieldError ? true : undefined}>
          <FieldLabel htmlFor="project-name">{t("projects.name")}</FieldLabel>
          <Input
            id="project-name"
            value={name}
            maxLength={100}
            onChange={(e) => setName(e.target.value)}
            aria-invalid={fieldError ? true : undefined}
            autoFocus
          />
          {fieldError && <FieldError>{t(fieldError)}</FieldError>}
        </Field>
        {mutation.isError && !fieldError && (
          <p role="alert" className="text-sm text-destructive">
            {t("common.error")}
          </p>
        )}
        <DialogFooter>
          <Button type="button" variant="outline" onClick={onDone}>
            {t("common.cancel")}
          </Button>
          <Button type="submit" disabled={!name.trim() || mutation.isPending}>
            {t("projects.save")}
          </Button>
        </DialogFooter>
      </form>
    </DialogContent>
  )
}

/** Adds a repository to a project, or edits one. Mounted per opening. */
function RepositoryForm({
  project,
  repository,
  onDone,
}: {
  project: Project
  repository: Repository | null
  onDone: () => void
}) {
  const { t } = useTranslation()
  const [url, setUrl] = useState(repository?.url ?? "")
  const [name, setName] = useState(repository?.name ?? "")
  const input = { name: name.trim(), url: url.trim() }
  const { mutation, fieldError } = useSave(
    () =>
      repository
        ? updateRepository(repository.id, input)
        : addRepository(project.id, input),
    onDone
  )

  return (
    <DialogContent>
      <form
        className="flex flex-col gap-4"
        onSubmit={(e) => {
          e.preventDefault()
          if (input.url) mutation.mutate()
        }}
      >
        <DialogHeader>
          <DialogTitle>
            {t(
              repository ? "projects.editRepository" : "projects.addRepository"
            )}
          </DialogTitle>
          <DialogDescription>
            {t("projects.repositoryDescription", { project: project.name })}
          </DialogDescription>
        </DialogHeader>
        <FieldGroup>
          <Field>
            <FieldLabel htmlFor="repository-url">
              {t("projects.repositoryUrl")}
            </FieldLabel>
            <Input
              id="repository-url"
              value={url}
              onChange={(e) => setUrl(e.target.value)}
              placeholder="git@github.com:me/project-api.git"
              className="font-mono"
              autoFocus
            />
            <FieldDescription>
              {t("projects.repositoryUrlHint")}
            </FieldDescription>
          </Field>
          <Field data-invalid={fieldError ? true : undefined}>
            <FieldLabel htmlFor="repository-name">
              {t("projects.repositoryName")}
            </FieldLabel>
            <Input
              id="repository-name"
              value={name}
              maxLength={100}
              onChange={(e) => setName(e.target.value)}
              placeholder={t("projects.repositoryNamePlaceholder")}
              className="font-mono"
              aria-invalid={fieldError ? true : undefined}
            />
            {fieldError ? (
              <FieldError>{t(fieldError)}</FieldError>
            ) : (
              <FieldDescription>
                {t("projects.repositoryNameHint")}
              </FieldDescription>
            )}
          </Field>
        </FieldGroup>
        {mutation.isError && !fieldError && (
          <p role="alert" className="text-sm text-destructive">
            {t("common.error")}
          </p>
        )}
        <DialogFooter>
          <Button type="button" variant="outline" onClick={onDone}>
            {t("common.cancel")}
          </Button>
          <Button type="submit" disabled={!input.url || mutation.isPending}>
            {t("projects.save")}
          </Button>
        </DialogFooter>
      </form>
    </DialogContent>
  )
}

import { useState } from "react"
import { useTranslation } from "react-i18next"
import { useMutation, useQueryClient } from "@tanstack/react-query"

import { Button } from "@/components/ui/button"
import {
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
  renameProject,
  updateRepository,
  WORKSPACE_KEY,
} from "@/pages/workspace/api"
import type { Project, Repository } from "@/pages/workspace/model"

/* -------------------------------------------------------------------------- */
/*  The forms a project is made and kept with: its name, its repositories.   */
/*  Each is a dialog's content, mounted per opening.                          */
/* -------------------------------------------------------------------------- */

/** The API's refusals a form shows at its field, by their code. */
const FORM_ERRORS: Partial<Record<string, TranslationKey>> = {
  name_in_use: "projects.nameInUse",
  repository_name_in_use: "projects.repositoryNameInUse",
  repository_name_invalid: "projects.repositoryNameInvalid",
  url_invalid: "projects.urlInvalid",
  user_not_found: "projects.userNotFound",
  already_member: "projects.alreadyMember",
  email_invalid: "projects.emailInvalid",
}

/** Saves, refreshes the workspace, and gives a refusal to show at its field. */
export function useSave<T>(
  save: () => Promise<T>,
  onDone: (result: T) => void
) {
  const queryClient = useQueryClient()
  const mutation = useMutation({
    mutationFn: save,
    onSuccess: async (result) => {
      await queryClient.invalidateQueries({ queryKey: WORKSPACE_KEY })
      onDone(result)
    },
  })
  const code = mutation.error instanceof ApiError ? mutation.error.code : null
  return { mutation, fieldError: code ? FORM_ERRORS[code] : undefined }
}

/** Creates a project, or renames one. */
export function ProjectForm({
  project,
  onDone,
  onCancel,
}: {
  project: Project | null
  onDone: (project: Project) => void
  onCancel: () => void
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
            {t(project ? "projects.renameTitle" : "projects.new")}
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
          <Button type="button" variant="outline" onClick={onCancel}>
            {t("common.cancel")}
          </Button>
          <Button type="submit" disabled={!name.trim() || mutation.isPending}>
            {t(project ? "projects.save" : "projects.create")}
          </Button>
        </DialogFooter>
      </form>
    </DialogContent>
  )
}

/** Adds a repository to a project, or edits one. */
export function RepositoryForm({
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

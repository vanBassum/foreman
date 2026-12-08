import { useState } from "react"
import { useTranslation } from "react-i18next"
import { useQueryClient } from "@tanstack/react-query"
import { toast } from "sonner"

import { ConfirmDialog } from "@/components/ConfirmDialog"
import { PageBody, Section } from "@/components/Page"
import { PersonAvatar } from "@/components/PersonAvatar"
import { Button } from "@/components/ui/button"
import { Field, FieldDescription, FieldError } from "@/components/ui/field"
import { Input } from "@/components/ui/input"
import { addMember, removeMember, WORKSPACE_KEY } from "@/pages/workspace/api"
import type { Member } from "@/pages/workspace/model"
import { useAuth } from "@/providers/AuthProvider"

import { useSave } from "./ProjectForms"
import { useProject } from "./ProjectLayout"

/**
 * Who is in the project. The owner shares it and takes people out. Which
 * runners they may use is set under Runners (ProjectRunners).
 */
export default function ProjectPeople() {
  const { t } = useTranslation()
  const project = useProject()
  const { user } = useAuth()
  const queryClient = useQueryClient()
  const [email, setEmail] = useState("")
  const [takingOut, setTakingOut] = useState<Member | null>(null)
  const refresh = () =>
    queryClient.invalidateQueries({ queryKey: WORKSPACE_KEY })

  const { mutation: share, fieldError } = useSave(
    () => addMember(project.id, email.trim()),
    () => setEmail("")
  )
  const people = [project.owner, ...project.members]

  return (
    <PageBody>
      <Section
        title={t("projects.people")}
        description={t(
          project.mine ? "projects.peopleHintOwner" : "projects.peopleHint",
          { name: project.owner.name }
        )}
      >
        <ul className="flex max-w-2xl flex-col divide-y rounded-lg border">
          {people.map((m) => (
            <li
              key={m.id}
              className="flex items-center gap-3 px-3 py-2 text-sm"
            >
              <PersonAvatar name={m.name} className="size-7" />
              <span className="min-w-0 flex-1 truncate">
                {m.name}
                {m.id === user?.id && (
                  <span className="text-muted-foreground">
                    {" "}
                    ({t("projects.you")})
                  </span>
                )}
                <span className="block truncate text-xs text-muted-foreground">
                  {m.email}
                </span>
              </span>
              {m.id === project.owner.id ? (
                <span className="text-xs text-muted-foreground">
                  {t("projects.owner")}
                </span>
              ) : (
                project.mine && (
                  <Button
                    variant="outline"
                    size="sm"
                    onClick={() => setTakingOut(m)}
                  >
                    {t("projects.remove")}
                  </Button>
                )
              )}
            </li>
          ))}
        </ul>
        {project.mine && (
          <form
            className="flex max-w-2xl flex-col gap-1.5"
            onSubmit={(e) => {
              e.preventDefault()
              if (email.trim()) share.mutate()
            }}
          >
            <Field data-invalid={fieldError ? true : undefined}>
              <div className="flex gap-2">
                <Input
                  type="email"
                  value={email}
                  onChange={(e) => setEmail(e.target.value)}
                  placeholder={t("projects.shareEmail")}
                  aria-label={t("projects.shareEmail")}
                  aria-invalid={fieldError ? true : undefined}
                />
                <Button
                  type="submit"
                  variant="outline"
                  disabled={!email.trim() || share.isPending}
                >
                  {t("projects.share")}
                </Button>
              </div>
              {fieldError ? (
                <FieldError>{t(fieldError)}</FieldError>
              ) : share.isError ? (
                <FieldError>{t("common.error")}</FieldError>
              ) : (
                <FieldDescription>{t("projects.shareHint")}</FieldDescription>
              )}
            </Field>
          </form>
        )}
      </Section>

      {takingOut && (
        <ConfirmDialog
          open
          title={t("projects.removeMember", { name: takingOut.name })}
          description={t("projects.removeMemberConfirm", {
            name: takingOut.name,
            project: project.name,
          })}
          confirmLabel={t("projects.remove")}
          onCancel={() => setTakingOut(null)}
          onConfirm={async () => {
            await removeMember(project.id, takingOut.id).then(refresh, () =>
              toast.error(t("common.error"))
            )
            setTakingOut(null)
          }}
        />
      )}
    </PageBody>
  )
}

import { useState } from "react"
import { useTranslation } from "react-i18next"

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
  FieldGroup,
  FieldLabel,
} from "@/components/ui/field"
import { Input } from "@/components/ui/input"
import {
  Select,
  SelectContent,
  SelectItem,
  SelectTrigger,
  SelectValue,
} from "@/components/ui/select"
import { Textarea } from "@/components/ui/textarea"

import { useWorkspace } from "./WorkspaceProvider"

/**
 * Starts a session. The worker may be chosen; left open, the session waits
 * for whichever worker takes it up. It works in all the project's repositories.
 */
export function NewSessionDialog() {
  const { newSessionFor, closeNewSession } = useWorkspace()
  return (
    <Dialog
      open={newSessionFor !== null}
      onOpenChange={(open) => !open && closeNewSession()}
    >
      {/* Mounted per opening, so every new session starts from an empty form. */}
      {newSessionFor !== null && (
        <NewSessionForm initialProjectId={newSessionFor} />
      )}
    </Dialog>
  )
}

/** No worker chosen: the session waits for whichever worker takes it up. */
const ANY = "any"

function NewSessionForm({ initialProjectId }: { initialProjectId: string }) {
  const { t } = useTranslation()
  const { projects, workers, createSession, closeNewSession } = useWorkspace()
  const [projectId, setProjectId] = useState(initialProjectId)
  const [workerId, setWorkerId] = useState(ANY)
  const [title, setTitle] = useState("")
  const [message, setMessage] = useState("")
  const [busy, setBusy] = useState(false)

  // The user's own workers, and those lent to the chosen project.
  const lent = projects.find((p) => p.id === projectId)?.lentWorkers ?? []
  const usable = workers.filter((w) => w.mine || lent.includes(w.id))
  const ready = projectId && message.trim() && !busy

  return (
    <DialogContent>
      <form
        className="flex flex-col gap-4"
        onSubmit={async (e) => {
          e.preventDefault()
          if (!ready) return
          setBusy(true)
          try {
            await createSession({
              projectId,
              workerId: workerId === ANY ? null : workerId,
              title: title.trim(),
              message: message.trim(),
            })
          } catch {
            // Reported already; the form stays open to try again.
          } finally {
            setBusy(false)
          }
        }}
      >
        <DialogHeader>
          <DialogTitle>{t("newSession.title")}</DialogTitle>
          <DialogDescription>{t("newSession.description")}</DialogDescription>
        </DialogHeader>

        <FieldGroup>
          <Field>
            <FieldLabel>{t("newSession.project")}</FieldLabel>
            <Select
              value={projectId}
              onValueChange={(id) => {
                setProjectId(id)
                setWorkerId(ANY)
              }}
            >
              <SelectTrigger className="w-full">
                <SelectValue placeholder={t("newSession.choose")} />
              </SelectTrigger>
              <SelectContent>
                {projects.map((p) => (
                  <SelectItem key={p.id} value={p.id}>
                    {p.name}
                  </SelectItem>
                ))}
              </SelectContent>
            </Select>
          </Field>

          {usable.length === 0 ? (
            <FieldDescription>{t("newSession.noWorkers")}</FieldDescription>
          ) : (
            <Field>
              <FieldLabel>{t("newSession.worker")}</FieldLabel>
              <Select value={workerId} onValueChange={setWorkerId}>
                <SelectTrigger className="w-full">
                  <SelectValue />
                </SelectTrigger>
                <SelectContent>
                  <SelectItem value={ANY}>
                    {t("newSession.anyWorker")}
                  </SelectItem>
                  {usable.map((w) => {
                    const name = w.mine
                      ? w.name
                      : t("newSession.lent", { name: w.name, owner: w.owner })
                    return (
                      <SelectItem key={w.id} value={w.id}>
                        {w.online ? name : t("newSession.offline", { name })}
                      </SelectItem>
                    )
                  })}
                </SelectContent>
              </Select>
            </Field>
          )}

          <Field>
            <FieldLabel htmlFor="new-session-title">
              {t("newSession.name")}
            </FieldLabel>
            <Input
              id="new-session-title"
              value={title}
              onChange={(e) => setTitle(e.target.value)}
              placeholder={t("newSession.namePlaceholder")}
            />
          </Field>

          <Field>
            <FieldLabel htmlFor="new-session-message">
              {t("newSession.message")}
            </FieldLabel>
            <Textarea
              id="new-session-message"
              value={message}
              onChange={(e) => setMessage(e.target.value)}
              rows={3}
              placeholder={t("newSession.messagePlaceholder")}
            />
          </Field>
        </FieldGroup>

        <DialogFooter>
          <Button type="button" variant="outline" onClick={closeNewSession}>
            {t("common.cancel")}
          </Button>
          <Button type="submit" disabled={!ready}>
            {t("newSession.start")}
          </Button>
        </DialogFooter>
      </form>
    </DialogContent>
  )
}

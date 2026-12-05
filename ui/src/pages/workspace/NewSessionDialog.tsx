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

import {
  AttachButton,
  DropZone,
  PendingFiles,
  useAddFiles,
} from "./AttachmentBits"
import { pastedFiles, usePendingAttachments } from "./attachments"
import { useWorkspace } from "./WorkspaceProvider"

/**
 * Starts a session. The worker may be chosen; left open, the session waits
 * for whichever worker takes it up. It works in all the project's repositories.
 */
export function NewSessionDialog() {
  const { newSessionFor, newSessionGoal, closeNewSession } = useWorkspace()
  return (
    <Dialog
      open={newSessionFor !== null}
      onOpenChange={(open) => !open && closeNewSession()}
    >
      {/* Mounted per opening, so every new session starts from an empty form. */}
      {newSessionFor !== null && (
        <NewSessionForm
          initialProjectId={newSessionFor}
          initialGoalId={newSessionGoal}
        />
      )}
    </Dialog>
  )
}

/** No worker chosen: the session waits for whichever worker takes it up. */
const ANY = "any"

/** No goal chosen. */
const NONE = "none"

function NewSessionForm({
  initialProjectId,
  initialGoalId,
}: {
  initialProjectId: string
  initialGoalId: string | null
}) {
  const { t } = useTranslation()
  const { projects, workers, goals, createSession, closeNewSession } =
    useWorkspace()
  const [projectId, setProjectId] = useState(initialProjectId)
  const [workerId, setWorkerId] = useState(ANY)
  const [goalId, setGoalId] = useState(initialGoalId ?? NONE)
  // Goals still to reach, and the one asked for.
  const projectGoals = goals.filter(
    (g) =>
      g.projectId === projectId &&
      (g.id === goalId || (g.status !== "done" && g.status !== "cancelled"))
  )
  const [title, setTitle] = useState("")
  const [message, setMessage] = useState("")
  const [busy, setBusy] = useState(false)

  // The user's own workers, and those lent to the chosen project.
  const lent = projects.find((p) => p.id === projectId)?.lentWorkers ?? []
  const usable = workers.filter((w) => w.mine || lent.includes(w.id))
  const pending = usePendingAttachments(projectId || null)
  const addFiles = useAddFiles(pending)
  // A message, files or both; files only once all of them are uploaded.
  const ready =
    projectId &&
    (message.trim() !== "" || pending.ids.length > 0) &&
    !pending.blocked &&
    !busy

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
              goalId: goalId === NONE ? null : goalId,
              attachmentIds: pending.ids,
            })
            pending.clear(true)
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
                setGoalId(NONE)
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

          {projectGoals.length > 0 && (
            <Field>
              <FieldLabel>{t("newSession.goal")}</FieldLabel>
              <Select value={goalId} onValueChange={setGoalId}>
                <SelectTrigger className="w-full">
                  <SelectValue />
                </SelectTrigger>
                <SelectContent>
                  <SelectItem value={NONE}>{t("newSession.noGoal")}</SelectItem>
                  {projectGoals.map((g) => (
                    <SelectItem key={g.id} value={g.id}>
                      {g.title}
                    </SelectItem>
                  ))}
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
            <DropZone
              pending={pending}
              className="rounded-md border shadow-xs focus-within:border-ring"
            >
              <PendingFiles pending={pending} />
              <Textarea
                id="new-session-message"
                value={message}
                onChange={(e) => setMessage(e.target.value)}
                onPaste={(e) => {
                  const files = pastedFiles(e.clipboardData)
                  if (files.length === 0) return
                  e.preventDefault()
                  addFiles(files)
                }}
                rows={3}
                placeholder={t("newSession.messagePlaceholder")}
                className="border-0 shadow-none focus-visible:ring-0"
              />
              <div className="flex items-center gap-2 px-1 pb-1">
                <AttachButton pending={pending} disabled={busy || !projectId} />
                <span className="text-xs text-muted-foreground">
                  {t("attachments.hint")}
                </span>
              </div>
            </DropZone>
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

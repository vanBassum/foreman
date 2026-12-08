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
 * Starts a session when its project is still to choose. With the project
 * known, a new session opens as an empty chat instead (DraftView).
 * The worker may be chosen; left open, the session waits for whichever
 * worker takes it up. It works in all the project's repositories.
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
export const ANY_WORKER = "any"

/** No goal chosen. */
export const NO_GOAL = "none"

/** The workers the user may run sessions of the project on: their own, and those shared with them in it. */
function useUsableWorkers(projectId: string) {
  const { projects, workers } = useWorkspace()
  const usable = projects.find((p) => p.id === projectId)?.usableWorkers ?? []
  return workers.filter((w) => usable.includes(w.id))
}

/** The goals of the project still to reach, and the one chosen. */
function useOpenGoals(projectId: string, chosen: string) {
  const { goals } = useWorkspace()
  return goals.filter(
    (g) =>
      g.projectId === projectId &&
      (g.id === chosen || (g.status !== "done" && g.status !== "cancelled"))
  )
}

/** The worker to run a new session on; nothing when the user has none. */
export function WorkerChoice({
  projectId,
  value,
  onValueChange,
  className,
}: {
  projectId: string
  value: string
  onValueChange: (workerId: string) => void
  className?: string
}) {
  const { t } = useTranslation()
  const usable = useUsableWorkers(projectId)
  if (usable.length === 0) return null
  return (
    <Select value={value} onValueChange={onValueChange}>
      <SelectTrigger className={className} aria-label={t("newSession.worker")}>
        <SelectValue />
      </SelectTrigger>
      <SelectContent>
        <SelectItem value={ANY_WORKER}>{t("newSession.anyWorker")}</SelectItem>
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
  )
}

/** The goal a new session works towards; nothing when the project has none open. */
export function GoalChoice({
  projectId,
  value,
  onValueChange,
  className,
}: {
  projectId: string
  value: string
  onValueChange: (goalId: string) => void
  className?: string
}) {
  const { t } = useTranslation()
  const goals = useOpenGoals(projectId, value)
  if (goals.length === 0) return null
  return (
    <Select value={value} onValueChange={onValueChange}>
      <SelectTrigger className={className} aria-label={t("newSession.goal")}>
        <SelectValue />
      </SelectTrigger>
      <SelectContent>
        <SelectItem value={NO_GOAL}>{t("newSession.noGoal")}</SelectItem>
        {goals.map((g) => (
          <SelectItem key={g.id} value={g.id}>
            {g.title}
          </SelectItem>
        ))}
      </SelectContent>
    </Select>
  )
}

function NewSessionForm({
  initialProjectId,
  initialGoalId,
}: {
  initialProjectId: string
  initialGoalId: string | null
}) {
  const { t } = useTranslation()
  const { projects, createSession, closeNewSession } = useWorkspace()
  const [projectId, setProjectId] = useState(initialProjectId)
  const [workerId, setWorkerId] = useState(ANY_WORKER)
  const [goalId, setGoalId] = useState(initialGoalId ?? NO_GOAL)
  const hasWorkers = useUsableWorkers(projectId).length > 0
  const hasGoals = useOpenGoals(projectId, goalId).length > 0
  const [title, setTitle] = useState("")
  const [message, setMessage] = useState("")
  const [busy, setBusy] = useState(false)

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
              workerId: workerId === ANY_WORKER ? null : workerId,
              title: title.trim(),
              message: message.trim(),
              goalId: goalId === NO_GOAL ? null : goalId,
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
                setWorkerId(ANY_WORKER)
                setGoalId(NO_GOAL)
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

          {hasWorkers ? (
            <Field>
              <FieldLabel>{t("newSession.worker")}</FieldLabel>
              <WorkerChoice
                projectId={projectId}
                value={workerId}
                onValueChange={setWorkerId}
                className="w-full"
              />
            </Field>
          ) : (
            <FieldDescription>{t("newSession.noWorkers")}</FieldDescription>
          )}

          {hasGoals && (
            <Field>
              <FieldLabel>{t("newSession.goal")}</FieldLabel>
              <GoalChoice
                projectId={projectId}
                value={goalId}
                onValueChange={setGoalId}
                className="w-full"
              />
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

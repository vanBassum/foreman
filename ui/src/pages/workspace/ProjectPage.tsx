import { useState } from "react"
import { Pencil, Plus, Target, Trash2 } from "lucide-react"
import { useQueryClient } from "@tanstack/react-query"
import { useTranslation } from "react-i18next"
import { Navigate, useNavigate, useParams } from "react-router-dom"
import { toast } from "sonner"

import { ConfirmDialog } from "@/components/ConfirmDialog"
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
import { Field, FieldGroup, FieldLabel } from "@/components/ui/field"
import { Input } from "@/components/ui/input"
import {
  Select,
  SelectContent,
  SelectItem,
  SelectTrigger,
  SelectValue,
} from "@/components/ui/select"
import { Textarea } from "@/components/ui/textarea"
import { cn } from "@/lib/utils"

import {
  createGoal,
  deleteGoal,
  updateGoal,
  WORKSPACE_KEY,
  type GoalInput,
} from "./api"
import {
  GOAL_STATUSES,
  type Goal,
  type GoalStatus,
  type Session,
  type SessionStatus,
} from "./model"
import { StatusDot } from "./SessionBits"
import { useWorkspace } from "./WorkspaceProvider"

/* -------------------------------------------------------------------------- */
/*  A project at a glance: its goals, each with the status people gave it    */
/*  and the sessions that work towards it, and the sessions on no goal.       */
/*  No tasks, order or planning: what there is to reach, and who is on it.    */
/* -------------------------------------------------------------------------- */

const GOAL_DOT: Record<GoalStatus, string> = {
  open: "border border-muted-foreground/60",
  inProgress: "bg-primary",
  done: "bg-emerald-500",
  cancelled: "bg-muted-foreground/30",
}

function GoalStatusSelect({
  value,
  onChange,
  className,
}: {
  value: GoalStatus
  onChange: (status: GoalStatus) => void
  className?: string
}) {
  const { t } = useTranslation()
  return (
    <Select value={value} onValueChange={(v) => onChange(v as GoalStatus)}>
      <SelectTrigger
        size="sm"
        className={cn("w-32", className)}
        aria-label={t("goals.status")}
      >
        <SelectValue />
      </SelectTrigger>
      <SelectContent>
        {GOAL_STATUSES.map((s) => (
          <SelectItem key={s} value={s}>
            <span
              className={cn("inline-block size-2 rounded-full", GOAL_DOT[s])}
            />
            {t(`goals.statuses.${s}`)}
          </SelectItem>
        ))}
      </SelectContent>
    </Select>
  )
}

/** The goal's sessions by status, the ones that need someone first. */
const PROGRESS_ORDER: SessionStatus[] = [
  "waiting",
  "running",
  "queued",
  "failed",
  "idle",
]

function GoalProgress({ goal }: { goal: Goal }) {
  const { t } = useTranslation()
  if (goal.sessions.total === 0)
    return (
      <span className="text-xs text-muted-foreground">
        {t("goals.noSessions")}
      </span>
    )
  return (
    <span className="flex flex-wrap items-center gap-x-3 gap-y-1 text-xs text-muted-foreground">
      {PROGRESS_ORDER.filter((s) => goal.sessions[s] > 0).map((s) => (
        <span key={s} className="inline-flex items-center gap-1.5">
          <StatusDot status={s} />
          {goal.sessions[s]} {t(`workspace.status.${s}`).toLowerCase()}
        </span>
      ))}
    </span>
  )
}

function SessionList({
  sessions,
  onOpen,
}: {
  sessions: Session[]
  onOpen: (session: Session) => void
}) {
  return (
    <ul className="flex flex-col">
      {sessions.map((s) => (
        <li key={s.id}>
          <button
            type="button"
            onClick={() => onOpen(s)}
            className="flex w-full items-center gap-2 rounded-md px-2 py-1 text-left text-xs hover:bg-muted"
          >
            <StatusDot status={s.status} />
            <span className="truncate">{s.title}</span>
          </button>
        </li>
      ))}
    </ul>
  )
}

export default function ProjectPage() {
  const { t } = useTranslation()
  const { projectId } = useParams()
  const navigate = useNavigate()
  const queryClient = useQueryClient()
  const { loaded, projects, goals, sessions, openSession, startNewSession } =
    useWorkspace()
  const [editing, setEditing] = useState<Goal | "new" | null>(null)
  const [deleting, setDeleting] = useState<Goal | null>(null)

  const project = projects.find((p) => p.id === projectId)
  if (!project) return loaded ? <Navigate to="/" replace /> : null

  const own = goals.filter((g) => g.projectId === project.id)
  const projectSessions = sessions.filter((s) => s.projectId === project.id)
  const loose = projectSessions.filter((s) => s.goalId === null)

  const refresh = () =>
    queryClient.invalidateQueries({ queryKey: WORKSPACE_KEY, exact: true })
  const fail = () => toast.error(t("common.error"))

  const open = (session: Session) => {
    openSession(session.id)
    navigate("/")
  }

  const setStatus = (goal: Goal, status: GoalStatus) =>
    updateGoal(goal.id, { status }).then(refresh, fail)

  return (
    <>
      <PageHeader
        icon={<Target />}
        title={project.name}
        description={t("goals.summary", {
          goals: own.length,
          sessions: projectSessions.length,
        })}
      >
        <Button
          variant="outline"
          size="sm"
          onClick={() => startNewSession(project.id)}
        >
          <Plus />
          {t("workspace.newSession")}
        </Button>
        <Button size="sm" onClick={() => setEditing("new")}>
          <Plus />
          {t("goals.new")}
        </Button>
      </PageHeader>

      <PageBody>
        <Section title={t("goals.title")} description={t("goals.description")}>
          {own.length === 0 ? (
            <p className="text-xs text-muted-foreground">{t("goals.empty")}</p>
          ) : (
            <ul className="flex flex-col divide-y rounded-lg border">
              {own.map((goal) => {
                const linked = projectSessions.filter(
                  (s) => s.goalId === goal.id
                )
                const closed =
                  goal.status === "done" || goal.status === "cancelled"
                return (
                  <li key={goal.id} className="flex flex-col gap-2 p-3">
                    <div className="flex flex-wrap items-start gap-3">
                      <div className="flex min-w-0 flex-1 flex-col gap-1">
                        <span
                          className={cn(
                            "text-sm font-medium",
                            closed && "text-muted-foreground",
                            goal.status === "cancelled" && "line-through"
                          )}
                        >
                          {goal.title}
                        </span>
                        {goal.description && (
                          <p className="line-clamp-3 text-xs whitespace-pre-line text-muted-foreground">
                            {goal.description}
                          </p>
                        )}
                        <GoalProgress goal={goal} />
                      </div>
                      <div className="flex items-center gap-1">
                        <GoalStatusSelect
                          value={goal.status}
                          onChange={(s) => setStatus(goal, s)}
                        />
                        <Button
                          variant="ghost"
                          size="icon-sm"
                          title={t("goals.newSession")}
                          aria-label={t("goals.newSession")}
                          onClick={() => startNewSession(project.id, goal.id)}
                        >
                          <Plus />
                        </Button>
                        <Button
                          variant="ghost"
                          size="icon-sm"
                          title={t("goals.edit")}
                          aria-label={t("goals.edit")}
                          onClick={() => setEditing(goal)}
                        >
                          <Pencil />
                        </Button>
                        <Button
                          variant="ghost"
                          size="icon-sm"
                          title={t("goals.delete")}
                          aria-label={t("goals.delete")}
                          onClick={() => setDeleting(goal)}
                        >
                          <Trash2 />
                        </Button>
                      </div>
                    </div>
                    {linked.length > 0 && (
                      <SessionList sessions={linked} onOpen={open} />
                    )}
                  </li>
                )
              })}
            </ul>
          )}
        </Section>

        {loose.length > 0 && (
          <Section title={t("goals.loose")} description={t("goals.looseHint")}>
            <SessionList sessions={loose} onOpen={open} />
          </Section>
        )}
      </PageBody>

      {editing !== null && (
        <GoalDialog
          goal={editing === "new" ? null : editing}
          onClose={() => setEditing(null)}
          onSave={async (input) => {
            if (editing === "new") await createGoal(project.id, input)
            else await updateGoal(editing.id, input)
            await refresh()
            setEditing(null)
          }}
        />
      )}

      {deleting && (
        <ConfirmDialog
          open
          title={t("goals.delete")}
          description={t("goals.deleteConfirm", { title: deleting.title })}
          confirmLabel={t("goals.delete")}
          onCancel={() => setDeleting(null)}
          onConfirm={async () => {
            await deleteGoal(deleting.id).then(refresh, fail)
            setDeleting(null)
          }}
        />
      )}
    </>
  )
}

function GoalDialog({
  goal,
  onClose,
  onSave,
}: {
  goal: Goal | null
  onClose: () => void
  onSave: (input: GoalInput) => Promise<void>
}) {
  const { t } = useTranslation()
  const [title, setTitle] = useState(goal?.title ?? "")
  const [description, setDescription] = useState(goal?.description ?? "")
  const [status, setStatus] = useState<GoalStatus>(goal?.status ?? "open")
  const [busy, setBusy] = useState(false)
  const ready = title.trim().length > 0 && !busy

  return (
    <Dialog open onOpenChange={(next) => !next && onClose()}>
      <DialogContent>
        <form
          className="flex flex-col gap-4"
          onSubmit={async (e) => {
            e.preventDefault()
            if (!ready) return
            setBusy(true)
            try {
              await onSave({
                title: title.trim(),
                description: description.trim(),
                status,
              })
            } catch {
              toast.error(t("common.error"))
            } finally {
              setBusy(false)
            }
          }}
        >
          <DialogHeader>
            <DialogTitle>{goal ? t("goals.edit") : t("goals.new")}</DialogTitle>
            <DialogDescription>{t("goals.formDescription")}</DialogDescription>
          </DialogHeader>

          <FieldGroup>
            <Field>
              <FieldLabel htmlFor="goal-title">{t("goals.name")}</FieldLabel>
              <Input
                id="goal-title"
                value={title}
                maxLength={200}
                onChange={(e) => setTitle(e.target.value)}
                autoFocus
              />
            </Field>
            <Field>
              <FieldLabel htmlFor="goal-description">
                {t("goals.details")}
              </FieldLabel>
              <Textarea
                id="goal-description"
                value={description}
                rows={4}
                onChange={(e) => setDescription(e.target.value)}
              />
            </Field>
            <Field>
              <FieldLabel>{t("goals.status")}</FieldLabel>
              <GoalStatusSelect
                value={status}
                onChange={setStatus}
                className="w-full"
              />
            </Field>
          </FieldGroup>

          <DialogFooter>
            <Button type="button" variant="outline" onClick={onClose}>
              {t("common.cancel")}
            </Button>
            <Button type="submit" disabled={!ready}>
              {t("goals.save")}
            </Button>
          </DialogFooter>
        </form>
      </DialogContent>
    </Dialog>
  )
}

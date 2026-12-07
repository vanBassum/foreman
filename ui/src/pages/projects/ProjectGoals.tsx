import { useState } from "react"
import { Bot, ChevronRight, Pencil, Plus, Target, Trash2 } from "lucide-react"
import { useQueryClient } from "@tanstack/react-query"
import { useTranslation } from "react-i18next"
import { toast } from "sonner"

import { ConfirmDialog } from "@/components/ConfirmDialog"
import { PageBody, Section } from "@/components/Page"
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
import { formatDate, formatRelative } from "@/lib/format"
import { cn } from "@/lib/utils"
import {
  createGoal,
  deleteGoal,
  updateGoal,
  WORKSPACE_KEY,
  type GoalInput,
} from "@/pages/workspace/api"
import {
  GOAL_STATUSES,
  type Goal,
  type GoalStatus,
  type Session,
  type SessionStatus,
} from "@/pages/workspace/model"
import { StatusDot } from "@/pages/workspace/SessionBits"
import { useShowSession } from "@/pages/workspace/SessionMenu"
import { useWorkspace } from "@/pages/workspace/WorkspaceProvider"

import { EmptyState } from "./EmptyState"
import { useProject } from "./ProjectLayout"

/* -------------------------------------------------------------------------- */
/*  A project's goals, each with the status people gave it and the sessions   */
/*  that work towards it.                                                     */
/*  No tasks, order or planning: what there is to reach, and who is on it.    */
/* -------------------------------------------------------------------------- */

export const isClosed = (goal: Goal) =>
  goal.status === "done" || goal.status === "cancelled"

const GOAL_DOT: Record<GoalStatus, string> = {
  open: "border border-muted-foreground/60",
  inProgress: "bg-primary",
  done: "bg-emerald-500",
  cancelled: "bg-muted-foreground/30",
}

export function GoalDot({ status }: { status: GoalStatus }) {
  return (
    <span
      className={cn(
        "inline-block size-2 shrink-0 rounded-full",
        GOAL_DOT[status]
      )}
    />
  )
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
            <GoalDot status={s} />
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
  "completed",
]

export function GoalProgress({ goal }: { goal: Goal }) {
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

/** Rows shown before "Show all": a long list must not push the rest away. */
const SESSIONS_SHOWN = 8

function SessionList({
  sessions,
  onOpen,
  className,
}: {
  sessions: Session[]
  onOpen: (session: Session) => void
  className?: string
}) {
  const { t } = useTranslation()
  const [all, setAll] = useState(false)
  const shown = all ? sessions : sessions.slice(0, SESSIONS_SHOWN)

  return (
    <div className={cn("flex flex-col", className)}>
      <ul className="flex flex-col">
        {shown.map((s) => (
          <li key={s.id}>
            <button
              type="button"
              onClick={() => onOpen(s)}
              className="flex w-full items-center gap-2 rounded-md px-2 py-1.5 text-left text-sm hover:bg-muted"
            >
              <StatusDot status={s.status} />
              <span
                className={cn(
                  "min-w-0 flex-1 truncate",
                  s.status === "waiting" && "font-medium"
                )}
              >
                {s.title}
              </span>
              {s.startedBy.kind === "ai" && (
                <Bot
                  aria-label={t("workspace.viaMcp", {
                    client: s.startedBy.client,
                  })}
                  className="size-3.5 shrink-0 text-muted-foreground"
                />
              )}
              <span className="hidden shrink-0 text-xs text-muted-foreground sm:inline">
                {t(`workspace.status.${s.status}`)}
              </span>
              <span
                className="shrink-0 text-right text-xs text-muted-foreground tabular-nums sm:w-24"
                title={formatDate(s.updatedAt)}
              >
                {formatRelative(s.updatedAt)}
              </span>
            </button>
          </li>
        ))}
      </ul>
      {sessions.length > SESSIONS_SHOWN && (
        <Button
          variant="ghost"
          size="sm"
          className="self-start text-muted-foreground"
          onClick={() => setAll(!all)}
        >
          {all
            ? t("project.showFewer")
            : t("project.showAll", { count: sessions.length })}
        </Button>
      )}
    </div>
  )
}

/**
 * The project's goals, each with the status people gave it and the sessions
 * that work towards it. Closed goals fold away below the current ones.
 */
export default function ProjectGoals() {
  const { t } = useTranslation()
  const project = useProject()
  const queryClient = useQueryClient()
  const { goals, sessions, startNewSession } = useWorkspace()
  const show = useShowSession()
  const [editing, setEditing] = useState<Goal | "new" | null>(null)
  const [deleting, setDeleting] = useState<Goal | null>(null)
  const [showClosed, setShowClosed] = useState(false)

  const own = goals.filter((g) => g.projectId === project.id)
  const current = own.filter((g) => !isClosed(g))
  const closed = own.filter(isClosed)
  const projectSessions = sessions.filter((s) => s.projectId === project.id)

  const refresh = () =>
    queryClient.invalidateQueries({ queryKey: WORKSPACE_KEY, exact: true })
  const fail = () => toast.error(t("common.error"))

  const setStatus = (goal: Goal, status: GoalStatus) =>
    updateGoal(goal.id, { status }).then(refresh, fail)

  const goalRow = (goal: Goal) => {
    const linked = projectSessions.filter((s) => s.goalId === goal.id)
    return (
      <li key={goal.id} className="flex flex-col gap-2 p-3">
        {/* Narrow, the actions go below the goal rather than squeeze it. */}
        <div className="flex flex-wrap items-start gap-3">
          <div className="flex min-w-48 flex-1 flex-col gap-1">
            <span className="flex items-center gap-2">
              <GoalDot status={goal.status} />
              <span
                className={cn(
                  "text-sm font-medium",
                  isClosed(goal) && "text-muted-foreground",
                  goal.status === "cancelled" && "line-through"
                )}
              >
                {goal.title}
              </span>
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
          <SessionList sessions={linked} onOpen={show} className="-mx-2" />
        )}
      </li>
    )
  }

  return (
    <PageBody>
      <Section
        title={t("goals.title")}
        description={t("goals.description")}
        actions={
          own.length > 0 && (
            <Button
              variant="outline"
              size="sm"
              onClick={() => setEditing("new")}
            >
              <Plus />
              {t("goals.new")}
            </Button>
          )
        }
      >
        {own.length === 0 ? (
          <EmptyState
            icon={<Target />}
            title={t("goals.emptyTitle")}
            description={t("goals.empty")}
          >
            <Button
              variant="outline"
              size="sm"
              onClick={() => setEditing("new")}
            >
              <Plus />
              {t("goals.new")}
            </Button>
          </EmptyState>
        ) : (
          <>
            {current.length > 0 ? (
              <ul className="flex flex-col divide-y rounded-lg border">
                {current.map(goalRow)}
              </ul>
            ) : (
              <p className="text-xs text-muted-foreground">
                {t("goals.allClosed")}
              </p>
            )}
            {closed.length > 0 && (
              <>
                <Button
                  variant="ghost"
                  size="sm"
                  className="self-start text-muted-foreground"
                  aria-expanded={showClosed}
                  onClick={() => setShowClosed(!showClosed)}
                >
                  <ChevronRight
                    className={cn(
                      "transition-transform",
                      showClosed && "rotate-90"
                    )}
                  />
                  {t("goals.closedCount", { count: closed.length })}
                </Button>
                {showClosed && (
                  <ul className="flex flex-col divide-y rounded-lg border">
                    {closed.map(goalRow)}
                  </ul>
                )}
              </>
            )}
          </>
        )}
      </Section>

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
    </PageBody>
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

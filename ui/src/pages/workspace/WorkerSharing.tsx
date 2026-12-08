import { useState, type ReactNode } from "react"
import { useTranslation } from "react-i18next"
import { useMutation, useQueryClient } from "@tanstack/react-query"
import type { TFunction } from "i18next"
import { toast } from "sonner"

import { Checkbox } from "@/components/ui/checkbox"
import {
  Select,
  SelectContent,
  SelectItem,
  SelectTrigger,
  SelectValue,
} from "@/components/ui/select"
import {
  shareWorker,
  unshareWorker,
  WORKSPACE_KEY,
  type ShareScope,
} from "@/pages/workspace/api"
import type { Project, WorkerShare } from "@/pages/workspace/model"
import { useAuth } from "@/providers/AuthProvider"

/* -------------------------------------------------------------------------- */
/*  With whom one of the user's workers is shared in one project. The same    */
/*  control on the Runners page (per runner, its projects) and in a           */
/*  project's runner settings (per project, the user's runners): both change  */
/*  the same share.                                                           */
/* -------------------------------------------------------------------------- */

type Choice = "none" | "all" | "some"

/** Who of the project the worker is shared with, in a few words. */
export function shareSummary(
  t: TFunction,
  project: Project,
  share: WorkerShare
): string {
  if (share.allMembers) return t("runners.everyone")
  const people = [project.owner, ...project.members]
  return share.members
    .map((id) => people.find((p) => p.id === id)?.name ?? "?")
    .join(", ")
}

/**
 * One of the user's workers in one project: only theirs, shared with everyone
 * in it, or with members picked. `children` names the row (the worker or the
 * project).
 */
export function WorkerShareRow({
  project,
  workerId,
  children,
}: {
  project: Project
  workerId: string
  children: ReactNode
}) {
  const { t } = useTranslation()
  const { user } = useAuth()
  const queryClient = useQueryClient()
  const share = project.sharedWorkers.find((s) => s.workerId === workerId)
  // "Some" picked, before any member is: nothing to save yet.
  const [picking, setPicking] = useState(false)
  const choice: Choice = share
    ? share.allMembers
      ? "all"
      : "some"
    : picking
      ? "some"
      : "none"
  const others = [project.owner, ...project.members].filter(
    (m) => m.id !== user?.id
  )

  const save = useMutation({
    mutationFn: (scope: ShareScope | null) =>
      scope
        ? shareWorker(project.id, workerId, scope)
        : unshareWorker(project.id, workerId),
    onSuccess: () => setPicking(false),
    onSettled: () => queryClient.invalidateQueries({ queryKey: WORKSPACE_KEY }),
    onError: () => toast.error(t("common.error")),
  })

  const choose = (next: Choice) => {
    if (next === "none") {
      setPicking(false)
      if (share) save.mutate(null)
    } else if (next === "all") save.mutate({ allMembers: true })
    else if (share?.allMembers)
      // From everyone to some: start from everyone, then take people out.
      save.mutate({ allMembers: false, members: others.map((m) => m.id) })
    else setPicking(true)
  }

  const toggle = (memberId: string, on: boolean) => {
    const current = share && !share.allMembers ? share.members : []
    const members = on
      ? [...current, memberId]
      : current.filter((id) => id !== memberId)
    save.mutate(members.length > 0 ? { allMembers: false, members } : null)
  }

  return (
    <li className="flex flex-col gap-2 px-3 py-2 text-sm">
      <div className="flex items-center justify-between gap-3">
        <div className="min-w-0 flex-1 truncate">{children}</div>
        {others.length === 0 ? (
          <span className="text-xs text-muted-foreground">
            {t("runners.nobodyElse")}
          </span>
        ) : (
          <Select
            value={choice}
            onValueChange={(v) => choose(v as Choice)}
            disabled={save.isPending}
          >
            <SelectTrigger
              size="sm"
              className="w-48"
              aria-label={t("runners.sharedWith")}
            >
              <SelectValue />
            </SelectTrigger>
            <SelectContent>
              <SelectItem value="none">{t("runners.onlyYou")}</SelectItem>
              <SelectItem value="all">{t("runners.everyone")}</SelectItem>
              <SelectItem value="some">{t("runners.some")}</SelectItem>
            </SelectContent>
          </Select>
        )}
      </div>
      {choice === "some" && (
        <div className="flex flex-wrap gap-x-4 gap-y-1.5">
          {others.map((m) => (
            <label
              key={m.id}
              className="flex items-center gap-2 text-xs text-muted-foreground"
            >
              <Checkbox
                checked={share?.members.includes(m.id) ?? false}
                disabled={save.isPending}
                onCheckedChange={(on) => toggle(m.id, on === true)}
              />
              {m.name}
            </label>
          ))}
        </div>
      )}
    </li>
  )
}

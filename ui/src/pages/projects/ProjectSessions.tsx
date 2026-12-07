import { useState } from "react"
import { MessagesSquare, Plus, Search } from "lucide-react"
import { useTranslation } from "react-i18next"
import { useSearchParams } from "react-router-dom"

import { PageBody } from "@/components/Page"
import { Button } from "@/components/ui/button"
import { Input } from "@/components/ui/input"
import { ToggleGroup, ToggleGroupItem } from "@/components/ui/toggle-group"
import type { SessionStatus } from "@/pages/workspace/model"
import { byRecentActivity } from "@/pages/workspace/sessionList"
import { useWorkspace } from "@/pages/workspace/WorkspaceProvider"

import { EmptyState } from "./EmptyState"
import { useProject } from "./ProjectLayout"
import { SessionTable } from "./SessionTable"

/* -------------------------------------------------------------------------- */
/*  All of a project's sessions, most recent first, narrowed down by status   */
/*  or by a word from their title. The status is in the address, so the       */
/*  overview's figures can link straight to it.                               */
/* -------------------------------------------------------------------------- */

/** In the order they matter to someone looking: the ones that need them first. */
const STATUSES: SessionStatus[] = [
  "waiting",
  "running",
  "queued",
  "failed",
  "idle",
  "completed",
]

const isStatus = (value: string | null): value is SessionStatus =>
  STATUSES.includes(value as SessionStatus)

export default function ProjectSessions() {
  const { t } = useTranslation()
  const project = useProject()
  const { sessions, startNewSession } = useWorkspace()
  const [params, setParams] = useSearchParams()
  const [query, setQuery] = useState("")

  const statusParam = params.get("status")
  const status = isStatus(statusParam) ? statusParam : null
  const own = sessions
    .filter((s) => s.projectId === project.id)
    .sort(byRecentActivity)
  const words = query.trim().toLowerCase()
  const shown = own.filter(
    (s) =>
      (status === null || s.status === status) &&
      (words === "" || s.title.toLowerCase().includes(words))
  )

  const setStatus = (next: SessionStatus | null) =>
    setParams(next ? { status: next } : {}, { replace: true })

  if (own.length === 0)
    return (
      <PageBody>
        <EmptyState
          icon={<MessagesSquare />}
          title={t("project.noSessionsTitle")}
          description={t("project.noSessions")}
        >
          <Button size="sm" onClick={() => startNewSession(project.id)}>
            <Plus />
            {t("workspace.newSession")}
          </Button>
        </EmptyState>
      </PageBody>
    )

  return (
    <PageBody className="gap-4">
      <div className="flex flex-wrap items-center gap-2">
        <div className="relative w-full sm:w-64">
          <Search className="pointer-events-none absolute top-1/2 left-2.5 size-4 -translate-y-1/2 text-muted-foreground" />
          <Input
            type="search"
            value={query}
            onChange={(e) => setQuery(e.target.value)}
            placeholder={t("project.searchSessions")}
            aria-label={t("project.searchSessions")}
            className="h-8 pl-8"
          />
        </div>
        <ToggleGroup
          type="single"
          variant="outline"
          size="sm"
          spacing={0}
          value={status ?? "all"}
          onValueChange={(v) => v && setStatus(isStatus(v) ? v : null)}
          aria-label={t("project.table.status")}
          className="flex-wrap"
        >
          <ToggleGroupItem value="all">
            {t("project.allStatuses")}
          </ToggleGroupItem>
          {STATUSES.map((s) => {
            const count = own.filter((x) => x.status === s).length
            return (
              <ToggleGroupItem
                key={s}
                value={s}
                disabled={count === 0 && status !== s}
              >
                {t(`workspace.status.${s}`)}
                <span className="text-muted-foreground tabular-nums">
                  {count}
                </span>
              </ToggleGroupItem>
            )
          })}
        </ToggleGroup>
      </div>

      {shown.length === 0 ? (
        <p className="py-6 text-center text-sm text-muted-foreground">
          {t("project.noMatchingSessions")}
        </p>
      ) : (
        <SessionTable sessions={shown} />
      )}
    </PageBody>
  )
}
